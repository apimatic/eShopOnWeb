using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// The subscribe flow: validate the plan, claim the shopper, ensure the billing customer, check for an
/// existing subscription, create one, and settle any write whose reply was lost.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const string CustomerReferencePrefix = "eshop-user-";
    private const string SubscriptionReferencePrefix = "eshop-sub-";

    /// <summary>Total time one request may spend on the billing system.</summary>
    private static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(30);

    /// <summary>Time allowed to find out what happened to a write; separate so it survives an expired budget.</summary>
    private static readonly TimeSpan SettleBudget = TimeSpan.FromSeconds(10);

    /// <summary>Longer than any request can live, so only an abandoned claim ever expires.</summary>
    private static readonly TimeSpan ClaimLifetime = TimeSpan.FromMinutes(2);

    private readonly IBillingGateway _gateway;
    private readonly ISubscriptionClaimStore _claims;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(IBillingGateway gateway, ISubscriptionClaimStore claims,
        IAppLogger<SubscriptionService> logger)
    {
        _gateway = gateway;
        _claims = claims;
        _logger = logger;
    }

    public Task<PlanCatalog> GetPlansAsync(CancellationToken cancellationToken) =>
        WithinBudgetAsync(_gateway.ListPlansAsync, cancellationToken);

    public Task<IReadOnlyList<CustomerSubscription>> GetSubscriptionsAsync(Subscriber subscriber,
        CancellationToken cancellationToken) =>
        WithinBudgetAsync<IReadOnlyList<CustomerSubscription>>(async token =>
        {
            // Read only: looking at your subscriptions must never create a billing customer.
            var customerId = await _gateway.FindCustomerIdAsync(CustomerReference(subscriber), token);
            if (customerId is null)
            {
                return Array.Empty<CustomerSubscription>();
            }

            var subscriptions = await _gateway.ListSubscriptionsAsync(customerId.Value, token);
            return subscriptions.OrderByDescending(s => s.CreatedAt).ToList();
        }, cancellationToken);

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle,
        CancellationToken cancellationToken)
    {
        using var deadline = new CancellationTokenSource(RequestBudget);
        using var beforeWrite = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, cancellationToken);

        try
        {
            var plan = await FindPlanAsync(planHandle, beforeWrite.Token);
            var customerReference = CustomerReference(subscriber);

            var attempt = await _claims.TryAcquireAsync(NewClaim(customerReference, plan.Handle), beforeWrite.Token);
            if (!attempt.Acquired)
            {
                var settled = await SettleHeldClaimAsync(attempt.Claim, plan.Handle, beforeWrite.Token);
                if (settled is not null)
                {
                    return settled;
                }

                // The blocking claim turned out to be finished and was released; take our own.
                attempt = await _claims.TryAcquireAsync(NewClaim(customerReference, plan.Handle), beforeWrite.Token);
                if (!attempt.Acquired)
                {
                    throw InProgress();
                }
            }

            // From here on a write may happen. A client that disconnects must not abandon it half way,
            // so only our own deadline cancels the remaining calls.
            return await EnsureSubscriptionAsync(subscriber, plan, attempt.Claim, deadline.Token);
        }
        catch (OperationCanceledException ex) when (deadline.IsCancellationRequested)
        {
            throw TimedOut(ex);
        }
    }

    private async Task<SubscribeResult> EnsureSubscriptionAsync(Subscriber subscriber, SubscriptionPlan plan,
        SubscriptionClaim claim, CancellationToken token)
    {
        var keepClaim = false;
        try
        {
            var customerId = await _gateway.FindCustomerIdAsync(claim.CustomerReference, token);
            if (customerId is null)
            {
                try
                {
                    customerId = await CreateCustomerAsync(subscriber, claim.CustomerReference, token);
                }
                catch (BillingException ex) when (ex.Failure == BillingFailure.OutcomeUnknown)
                {
                    keepClaim = true;
                    await MarkUnconfirmedAsync(claim, SubscriptionClaimStatus.CustomerUnconfirmed);
                    throw new BillingException(BillingFailure.Unavailable,
                        "The billing system did not confirm your account. Nothing was subscribed; please try again.", ex);
                }
            }

            var existing = await FindLiveAsync(customerId.Value, plan.Handle, token);
            if (existing is not null)
            {
                return new SubscribeResult(SubscribeOutcome.AlreadySubscribed, plan.Handle, existing);
            }

            token.ThrowIfCancellationRequested();
            try
            {
                var created = await _gateway.CreateSubscriptionAsync(customerId.Value, plan.Handle,
                    claim.SubscriptionReference, token);
                _logger.LogInformation("Subscription {SubscriptionId} created for billing customer {CustomerId} ({Reference}).",
                    created.Id ?? 0, customerId.Value, claim.SubscriptionReference);
                return new SubscribeResult(SubscribeOutcome.Created, plan.Handle, created);
            }
            catch (BillingException ex) when (ex.Failure == BillingFailure.OutcomeUnknown)
            {
                var found = await TryFindWrittenAsync(customerId.Value, claim);
                if (found is not null)
                {
                    return new SubscribeResult(SubscribeOutcome.Created, plan.Handle, found);
                }

                keepClaim = true;
                await MarkUnconfirmedAsync(claim, SubscriptionClaimStatus.SubscriptionUnconfirmed);
                _logger.LogWarning("Subscription outcome unknown ({Reference}); claim kept until it can be settled.",
                    claim.SubscriptionReference);
                return new SubscribeResult(SubscribeOutcome.Pending, plan.Handle, null);
            }
        }
        finally
        {
            if (!keepClaim)
            {
                await ReleaseAsync(claim);
            }
        }
    }

    /// <summary>
    /// Deals with a claim somebody else holds.
    /// </summary>
    /// <returns>The answer for the caller, or null when the claim was settled and released.</returns>
    private async Task<SubscribeResult?> SettleHeldClaimAsync(SubscriptionClaim held, string planHandle,
        CancellationToken token)
    {
        if (held.Status != SubscriptionClaimStatus.SubscriptionUnconfirmed)
        {
            throw InProgress();
        }

        var customerId = await _gateway.FindCustomerIdAsync(held.CustomerReference, token);
        var found = customerId is null ? null : await FindWrittenAsync(customerId.Value, held, token);
        if (found is null)
        {
            // Still not visible. Wait for the claim to expire before risking a second create.
            return held.PlanHandle == planHandle
                ? new SubscribeResult(SubscribeOutcome.Pending, planHandle, null)
                : throw InProgress();
        }

        await ReleaseAsync(held);
        return held.PlanHandle == planHandle
            ? new SubscribeResult(SubscribeOutcome.AlreadySubscribed, planHandle, found)
            : null;
    }

    private async Task<int> CreateCustomerAsync(Subscriber subscriber, string reference, CancellationToken token)
    {
        try
        {
            var id = await _gateway.CreateCustomerAsync(ProfileFor(subscriber, reference), token);
            _logger.LogInformation("Billing customer {CustomerId} created.", id);
            return id;
        }
        catch (BillingException ex) when (ex.Failure is BillingFailure.OutcomeUnknown or BillingFailure.Rejected)
        {
            // Either our create landed and the reply was lost, or the reference is already taken.
            using var settle = new CancellationTokenSource(SettleBudget);
            int? existing = null;
            try
            {
                existing = await _gateway.FindCustomerIdAsync(reference, settle.Token);
            }
            catch (Exception lookup) when (lookup is BillingException or OperationCanceledException)
            {
                _logger.LogWarning("Could not re-read the billing customer after a failed create.");
            }

            if (existing is null)
            {
                throw;
            }

            return existing.Value;
        }
    }

    private async Task<SubscriptionPlan> FindPlanAsync(string planHandle, CancellationToken token)
    {
        var catalog = await _gateway.ListPlansAsync(token);
        var plan = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
        if (plan is not null)
        {
            return plan;
        }

        if (catalog.IsTruncated)
        {
            throw new BillingException(BillingFailure.ProviderError,
                "The plan could not be verified because the plan list is too long to read completely.");
        }

        var available = string.Join(", ", catalog.Plans.Select(p => p.Handle));
        throw new BillingException(BillingFailure.InvalidPlan,
            $"Unknown plan '{planHandle}'. Available plans: {available}.");
    }

    private async Task<CustomerSubscription?> FindLiveAsync(int customerId, string planHandle, CancellationToken token)
    {
        var subscriptions = await _gateway.ListSubscriptionsAsync(customerId, token);
        return subscriptions.FirstOrDefault(s => s.IsLive && s.PlanHandle == planHandle);
    }

    /// <summary>Looks for the subscription a claim tried to write: by our reference, else by live plan.</summary>
    private async Task<CustomerSubscription?> FindWrittenAsync(int customerId, SubscriptionClaim claim,
        CancellationToken token)
    {
        var subscriptions = await _gateway.ListSubscriptionsAsync(customerId, token);
        return subscriptions.FirstOrDefault(s => s.Reference == claim.SubscriptionReference)
            ?? subscriptions.FirstOrDefault(s => s.IsLive && s.PlanHandle == claim.PlanHandle);
    }

    private async Task<CustomerSubscription?> TryFindWrittenAsync(int customerId, SubscriptionClaim claim)
    {
        using var settle = new CancellationTokenSource(SettleBudget);
        try
        {
            return await FindWrittenAsync(customerId, claim, settle.Token);
        }
        catch (Exception ex) when (ex is BillingException or OperationCanceledException)
        {
            _logger.LogWarning("Could not re-read subscriptions to settle {Reference}.", claim.SubscriptionReference);
            return null;
        }
    }

    private async Task MarkUnconfirmedAsync(SubscriptionClaim claim, SubscriptionClaimStatus status)
    {
        claim.MarkUnconfirmed(status);
        try
        {
            await _claims.UpdateAsync(claim, CancellationToken.None);
        }
        catch (Exception ex)
        {
            // The claim stays InProgress and expires on its own; the next request reads the provider first.
            _logger.LogWarning("Could not record an unconfirmed claim: {Error}", ex.GetType().Name);
        }
    }

    private async Task ReleaseAsync(SubscriptionClaim claim)
    {
        try
        {
            await _claims.ReleaseAsync(claim, CancellationToken.None);
        }
        catch (Exception ex)
        {
            // Never hide the result of the request behind a failed clean-up: the claim expires.
            _logger.LogWarning("Could not release a subscription claim: {Error}", ex.GetType().Name);
        }
    }

    private static async Task<T> WithinBudgetAsync<T>(Func<CancellationToken, Task<T>> call,
        CancellationToken cancellationToken)
    {
        using var deadline = new CancellationTokenSource(RequestBudget);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, cancellationToken);
        try
        {
            return await call(linked.Token);
        }
        catch (OperationCanceledException ex) when (deadline.IsCancellationRequested)
        {
            throw TimedOut(ex);
        }
    }

    private static SubscriptionClaim NewClaim(string customerReference, string planHandle) =>
        new(customerReference, planHandle, $"{SubscriptionReferencePrefix}{Guid.NewGuid():N}",
            DateTimeOffset.UtcNow.Add(ClaimLifetime));

    /// <summary>
    /// Derived from the user name (not the database id, which the in-memory store regenerates) and
    /// lower-cased, because the token carries the name as it was typed at sign-in.
    /// </summary>
    public static string CustomerReference(Subscriber subscriber) =>
        CustomerReferencePrefix + subscriber.UserName.Trim().ToLowerInvariant();

    private static BillingCustomerProfile ProfileFor(Subscriber subscriber, string reference)
    {
        // eShopOnWeb stores no person names, so derive them from the mailbox part of the address.
        var mailbox = subscriber.Email.Split('@')[0];
        var parts = mailbox.Split(new[] { '.', '_' }, 2, StringSplitOptions.RemoveEmptyEntries);
        var firstName = parts.Length > 0 ? parts[0] : "eShop";
        var lastName = parts.Length > 1 ? parts[1] : "Shopper";

        return new BillingCustomerProfile(reference, subscriber.Email, firstName, lastName);
    }

    private static BillingException InProgress() => new(BillingFailure.InProgress,
        "A subscription request for your account is still being processed. Please try again shortly.");

    private static BillingException TimedOut(Exception inner) => new(BillingFailure.Unavailable,
        "The billing system did not answer in time. Please try again.", inner);
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// The subscribe flow. The billing provider is the source of truth for customers and
/// subscriptions; the local claim only stops the same write being requested twice.
/// Each write follows: claim, read what the provider holds, call it, release the claim.
/// The read comes after the claim because the provider shows a subscription while it is still
/// being created, and may yet roll it back.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    /// <summary>Ceiling for all provider calls made for one request.</summary>
    private static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(30);

    /// <summary>Separate ceiling for finding out what happened to a failed write.</summary>
    private static readonly TimeSpan SettlementBudget = TimeSpan.FromSeconds(10);

    /// <summary>Longer than both budgets together, so a claim this old has no live owner.</summary>
    private static readonly TimeSpan ClaimLease = TimeSpan.FromMinutes(2);

    private const string ReferencePrefix = "eshop:";
    private const string LastName = "eShopOnWeb";

    private readonly IBillingGateway _billing;
    private readonly ISubscriptionClaimStore _claims;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(IBillingGateway billing,
        ISubscriptionClaimStore claims,
        IAppLogger<SubscriptionService> logger)
    {
        _billing = billing;
        _claims = claims;
        _logger = logger;
    }

    public Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken) =>
        WithinBudgetAsync(_billing.ListPlansAsync, cancellationToken);

    public Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(Subscriber subscriber,
        CancellationToken cancellationToken) =>
        WithinBudgetAsync<IReadOnlyList<CustomerSubscription>>(async token =>
        {
            // Reading never creates anything: a shopper with no billing customer has no subscriptions.
            var customer = await _billing.FindCustomerAsync(CustomerReference(subscriber), token);
            if (customer is null)
            {
                return Array.Empty<CustomerSubscription>();
            }

            var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, token);
            return subscriptions.OrderByDescending(s => s.CreatedAt).ToList();
        }, cancellationToken);

    public Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle,
        CancellationToken cancellationToken) =>
        WithinBudgetAsync(async token =>
        {
            // Only a plan this store lists may be subscribed to, checked before any write.
            var plan = await FindPlanAsync(planHandle, token);
            var customer = await EnsureCustomerAsync(subscriber, token);
            return await SubscribeCustomerAsync(subscriber, customer, plan, token);
        }, cancellationToken);

    private async Task<SubscriptionPlan> FindPlanAsync(string planHandle, CancellationToken cancellationToken)
    {
        var catalog = await _billing.ListPlansAsync(cancellationToken);
        var plan = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
        if (plan is not null)
        {
            return plan;
        }

        if (catalog.Truncated)
        {
            throw new BillingException(BillingFailure.Unavailable,
                "The plan catalogue is too large to verify the requested plan.");
        }

        throw new BillingException(BillingFailure.UnknownPlan, "No subscription plan with that handle is offered.");
    }

    private async Task<BillingCustomer> EnsureCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(subscriber);
        var customer = await _billing.FindCustomerAsync(reference, cancellationToken);
        if (customer is not null)
        {
            return customer;
        }

        var key = $"customer:{Digest(reference)}";
        var claim = await _claims.TryAcquireAsync(key, ClaimLease, cancellationToken);
        if (!claim.Acquired)
        {
            return await _billing.FindCustomerAsync(reference, cancellationToken)
                ?? throw InProgress(claim.Status);
        }

        var outcomeUnknown = false;
        try
        {
            // Look again now that nobody else can be creating it.
            customer = await _billing.FindCustomerAsync(reference, cancellationToken);
            if (customer is not null)
            {
                return customer;
            }

            try
            {
                customer = await _billing.CreateCustomerAsync(NewCustomer(subscriber, reference), cancellationToken);
            }
            catch (BillingException ex) when (ex.Failure == BillingFailure.OutcomeUnknown)
            {
                _logger.LogWarning("Customer creation had an unknown outcome; looking the customer up by reference.");
                customer = await SettleAsync(token => _billing.FindCustomerAsync(reference, token), ex);
            }
            catch (BillingException ex) when (ex.Failure == BillingFailure.Rejected)
            {
                // Most often the reference is already taken: someone else created this customer.
                customer = await _billing.FindCustomerAsync(reference, cancellationToken);
                if (customer is null)
                {
                    throw;
                }
            }

            _logger.LogInformation("Billing customer {CustomerId} is ready.", customer.Id);
            return customer;
        }
        catch (BillingException ex) when (ex.Failure == BillingFailure.OutcomeUnknown)
        {
            outcomeUnknown = true;
            throw;
        }
        finally
        {
            await CloseClaimAsync(key, claim.OwnerToken, outcomeUnknown);
        }
    }

    private async Task<SubscribeResult> SubscribeCustomerAsync(Subscriber subscriber, BillingCustomer customer,
        SubscriptionPlan plan, CancellationToken cancellationToken)
    {
        var key = $"subscription:{Digest(CustomerReference(subscriber))}:{plan.Handle}";
        var claim = await _claims.TryAcquireAsync(key, ClaimLease, cancellationToken);
        if (!claim.Acquired)
        {
            // While another request is mid-write the provider cannot be trusted to show the final
            // result. Only once that request has given up is what it shows worth returning.
            if (claim.Status == SubscriptionClaimStatus.Unknown)
            {
                var confirmed = FindLive(await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken), plan.Handle);
                if (confirmed is not null)
                {
                    return new SubscribeResult(confirmed, Created: false);
                }
            }

            throw InProgress(claim.Status);
        }

        var outcomeUnknown = false;
        try
        {
            var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken);
            var existing = FindLive(subscriptions, plan.Handle);
            if (existing is not null)
            {
                _logger.LogInformation("Customer {CustomerId} already holds plan {PlanHandle} as subscription {SubscriptionId}.",
                    customer.Id, plan.Handle, existing.Id);
                return new SubscribeResult(existing, Created: false);
            }

            var reference = SubscriptionReference(subscriber, plan, subscriptions);
            CustomerSubscription subscription;
            try
            {
                subscription = await _billing.CreateSubscriptionAsync(
                    new NewSubscription(customer.Id, plan.Handle, reference), cancellationToken);
            }
            catch (BillingException ex) when (ex.Failure == BillingFailure.OutcomeUnknown)
            {
                _logger.LogWarning("Subscription creation for customer {CustomerId} on plan {PlanHandle} had an unknown outcome; checking the provider.",
                    customer.Id, plan.Handle);
                subscription = await SettleAsync(async token =>
                    await _billing.FindSubscriptionAsync(reference, token)
                        ?? FindLive(await _billing.ListSubscriptionsAsync(customer.Id, token), plan.Handle), ex);
            }

            _logger.LogInformation("Created subscription {SubscriptionId} on plan {PlanHandle} for customer {CustomerId}.",
                subscription.Id, plan.Handle, customer.Id);
            return new SubscribeResult(subscription, Created: true);
        }
        catch (BillingException ex) when (ex.Failure == BillingFailure.OutcomeUnknown)
        {
            outcomeUnknown = true;
            throw;
        }
        finally
        {
            await CloseClaimAsync(key, claim.OwnerToken, outcomeUnknown);
        }
    }

    // The reference the subscription is created with and looked up by if the call fails. It moves on
    // once an earlier subscription has used it up, so a shopper can subscribe again after cancelling.
    private static string SubscriptionReference(Subscriber subscriber, SubscriptionPlan plan,
        IEnumerable<CustomerSubscription> subscriptions)
    {
        var stem = $"{CustomerReference(subscriber)}:{plan.Handle}:";
        var used = subscriptions.Count(s => s.PlanHandle == plan.Handle
            ? s.IsEnded
            : s.Reference?.StartsWith(stem, StringComparison.Ordinal) == true);
        return stem + used;
    }

    /// <summary>
    /// Re-reads the provider after a write whose outcome is unknown. Uses its own token because the
    /// request's may already be cancelled.
    /// </summary>
    private async Task<T> SettleAsync<T>(Func<CancellationToken, Task<T?>> lookUp, BillingException failure)
        where T : class
    {
        T? found = null;
        using (var settlement = new CancellationTokenSource(SettlementBudget))
        {
            try
            {
                found = await lookUp(settlement.Token);
            }
            catch (Exception ex) when (ex is BillingException or OperationCanceledException)
            {
                _logger.LogWarning("The provider could not be re-read to settle a write: {Reason}", ex.GetType().Name);
            }
        }

        return found ?? throw new BillingException(BillingFailure.OutcomeUnknown,
            "The billing provider did not confirm the request. It may still have been applied: check your subscriptions before trying again.",
            failure);
    }

    /// <summary>
    /// Releases a claim, or keeps it marked unknown so that an immediate retry cannot create a
    /// duplicate. Not tied to the request's token: it must happen even if the caller has left.
    /// </summary>
    private async Task CloseClaimAsync(string key, Guid ownerToken, bool outcomeUnknown)
    {
        try
        {
            if (outcomeUnknown)
            {
                await _claims.MarkUnknownAsync(key, ownerToken, CancellationToken.None);
            }
            else
            {
                await _claims.ReleaseAsync(key, ownerToken, CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            // The provider already holds the truth; the claim simply expires with its lease.
            _logger.LogWarning("Could not close a billing claim: {Reason}", ex.GetType().Name);
        }
    }

    private static async Task<T> WithinBudgetAsync<T>(Func<CancellationToken, Task<T>> call,
        CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(RequestBudget);
        try
        {
            return await call(budget.Token);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new BillingException(BillingFailure.Timeout, "The billing provider did not answer in time.", ex);
        }
    }

    private static CustomerSubscription? FindLive(IEnumerable<CustomerSubscription> subscriptions, string planHandle) =>
        subscriptions.FirstOrDefault(s => s.PlanHandle == planHandle && !s.IsEnded);

    private static BillingException InProgress(SubscriptionClaimStatus status) =>
        new(BillingFailure.InProgress, status == SubscriptionClaimStatus.Unknown
            ? "An earlier request has not been confirmed by the billing provider yet. Check your subscriptions and try again in a few minutes."
            : "This subscription request is already being processed. Check your subscriptions in a moment.");

    // Derived from the user name, not the identity row id: the name is what the token carries and it
    // survives a re-seeded user database, so one shopper maps to one billing customer.
    private static string CustomerReference(Subscriber subscriber) =>
        ReferencePrefix + subscriber.UserName.ToLowerInvariant();

    // The reference holds the user name, usually an email address. Claim keys turn up in database
    // error messages and logs, so they carry a digest of it instead.
    private static string Digest(string reference) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(reference)));

    private static NewBillingCustomer NewCustomer(Subscriber subscriber, string reference)
    {
        var email = string.IsNullOrWhiteSpace(subscriber.Email) ? subscriber.UserName : subscriber.Email;
        var localPart = email.Split('@')[0];
        return new NewBillingCustomer(reference, localPart.Length > 0 ? localPart : email, LastName, email);
    }
}

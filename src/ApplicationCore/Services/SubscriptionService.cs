using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// The subscribe flow. The billing system is the source of truth for every read; the only thing stored
/// here is a <see cref="BillingClaim"/> per create, which stops duplicate requests from both creating.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const int MaxClaimsPerSweep = 50;

    private readonly IBillingGateway _gateway;
    private readonly IBillingClaimStore _claims;
    private readonly BillingTimings _timings;
    private readonly TimeProvider _clock;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(IBillingGateway gateway,
        IBillingClaimStore claims,
        BillingTimings timings,
        TimeProvider clock,
        IAppLogger<SubscriptionService> logger)
    {
        _gateway = gateway;
        _claims = claims;
        _timings = timings;
        _clock = clock;
        _logger = logger;
    }

    public Task<SubscriptionPlanList> ListPlansAsync(CancellationToken cancellationToken = default) =>
        WithinReadBudget(_gateway.ListPlansAsync, cancellationToken);

    public Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(string userName, CancellationToken cancellationToken = default) =>
        WithinReadBudget(async token =>
        {
            var (_, subscriptions) = await ReadAccountAsync(BillingReferences.ForCustomer(userName), token);
            return subscriptions;
        }, cancellationToken);

    public async Task<SubscribeResult> SubscribeAsync(string userName, string? planHandle, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new BillingException(BillingFailure.InvalidRequest, "A planHandle is required.");
        }

        var (customerId, subscriptions) = await WithinReadBudget(async token =>
        {
            await EnsurePlanIsOfferedAsync(planHandle, token);
            return await ReadAccountAsync(BillingReferences.ForCustomer(userName), token);
        }, cancellationToken);

        var current = subscriptions.FirstOrDefault(s => s.PlanHandle == planHandle && !s.HasEnded);
        if (current is not null)
        {
            return new SubscribeResult(SubscribeStatus.AlreadySubscribed, current);
        }

        // From here on the caller's cancellation is ignored: a closed browser tab must not leave a create half done.
        var reference = BillingReferences.ForNextSubscription(userName, planHandle, subscriptions);
        var deadline = _clock.GetUtcNow() + _timings.DuplicateWait;

        while (true)
        {
            BillingClaim? claim;
            var held = await _claims.FindAsync(reference);
            if (held is null)
            {
                // Of two requests that get here together, the store refuses one.
                claim = await _claims.TryClaimAsync(reference, BillingClaimKind.Subscription, NewLease());
            }
            else
            {
                (var settled, claim) = await TryResolveHeldClaimAsync(held);
                if (settled is not null)
                {
                    return settled;
                }
            }

            if (claim is not null)
            {
                return await CreateSubscriptionAsync(claim, userName, planHandle, customerId);
            }

            if (_clock.GetUtcNow() >= deadline)
            {
                return new SubscribeResult(SubscribeStatus.Pending, null);
            }

            await Task.Delay(_timings.DuplicatePollInterval, CancellationToken.None);
        }
    }

    public async Task SettleClaimsAsync(CancellationToken cancellationToken = default)
    {
        var unsettled = await _claims.ListUnsettledAsync(_clock.GetUtcNow(), MaxClaimsPerSweep, cancellationToken);

        foreach (var claim in unsettled)
        {
            try
            {
                var providerId = await WithinReadBudget(token => FindProviderIdAsync(claim, token), cancellationToken);
                if (providerId is not null)
                {
                    await _claims.CompleteAsync(claim, providerId.Value);
                    _logger.LogInformation("Billing claim {Reference} settled: the record exists with id {ProviderId}.", claim.Reference, providerId);
                }
                else if (claim.IsLeaseExpired(_clock.GetUtcNow()))
                {
                    await _claims.ReleaseAsync(claim);
                    _logger.LogWarning("Billing claim {Reference} released: nothing was created for it.", claim.Reference);
                }
            }
            catch (BillingException ex)
            {
                _logger.LogWarning("Billing claim {Reference} is still unsettled: {Reason}", claim.Reference, ex.Message);
            }
        }
    }

    private async Task EnsurePlanIsOfferedAsync(string planHandle, CancellationToken cancellationToken)
    {
        var offered = await _gateway.ListPlansAsync(cancellationToken);
        if (offered.Plans.Any(p => p.Handle == planHandle))
        {
            return;
        }

        if (offered.IsTruncated)
        {
            throw new BillingException(BillingFailure.ProviderFault, "The plan could not be verified because the plan catalog is too large.");
        }

        throw new BillingException(BillingFailure.InvalidRequest, "The requested plan is not available.");
    }

    private async Task<(int? CustomerId, IReadOnlyList<CustomerSubscription> Subscriptions)> ReadAccountAsync(
        string customerReference, CancellationToken cancellationToken)
    {
        var customerId = await _gateway.FindCustomerAsync(customerReference, cancellationToken);
        return customerId is null
            ? (null, Array.Empty<CustomerSubscription>())
            : (customerId, await _gateway.ListSubscriptionsAsync(customerId.Value, cancellationToken));
    }

    /// <summary>
    /// Looks at a claim another request holds. Returns a result when that request's outcome is known, or the
    /// claim itself when it was abandoned and is now ours. Returns neither while the other request is at work.
    /// </summary>
    private async Task<(SubscribeResult? Settled, BillingClaim? TakenOver)> TryResolveHeldClaimAsync(BillingClaim held)
    {
        if (IsInProgress(held))
        {
            return (null, null);
        }

        var subscription = await WithinReadBudget(token => _gateway.FindSubscriptionAsync(held.Reference, token), CancellationToken.None);
        if (subscription is not null)
        {
            if (held.Status != BillingClaimStatus.Completed)
            {
                await _claims.CompleteAsync(held, subscription.Id);
            }

            return (new SubscribeResult(SubscribeStatus.AlreadySubscribed, subscription), null);
        }

        if (!held.IsLeaseExpired(_clock.GetUtcNow()))
        {
            return held.Status == BillingClaimStatus.Unknown
                ? (new SubscribeResult(SubscribeStatus.Pending, null), null)
                : (null, null);
        }

        return (null, await TryTakeOverAsync(held));
    }

    private async Task<SubscribeResult> CreateSubscriptionAsync(BillingClaim claim, string userName, string planHandle, int? customerId)
    {
        int existingCustomerId;
        try
        {
            existingCustomerId = customerId ?? await EnsureCustomerAsync(userName);
        }
        catch
        {
            // The subscription was never sent, so nothing stands in the way of another try.
            await _claims.ReleaseAsync(claim);
            throw;
        }

        CustomerSubscription subscription;
        try
        {
            subscription = await _gateway.CreateSubscriptionAsync(existingCustomerId, planHandle, claim.Reference);
        }
        catch (BillingException ex) when (ex.Failure == BillingFailure.OutcomeUnknown)
        {
            await _claims.MarkUnknownAsync(claim);
            _logger.LogWarning("Outcome of creating subscription {Reference} is unknown; it will be settled later.", claim.Reference);
            return new SubscribeResult(SubscribeStatus.Pending, null);
        }
        catch (BillingException)
        {
            await _claims.ReleaseAsync(claim);
            throw;
        }

        await RecordCompletionAsync(claim, subscription.Id);
        _logger.LogInformation("Subscription {Reference} to plan {PlanHandle} created with id {SubscriptionId}, state {State}.",
            claim.Reference, planHandle, subscription.Id, subscription.State);

        return new SubscribeResult(SubscribeStatus.Created, subscription);
    }

    /// <summary>Another request for a different plan may be creating the same customer, so this claims it too.</summary>
    private async Task<int> EnsureCustomerAsync(string userName)
    {
        var reference = BillingReferences.ForCustomer(userName);
        var deadline = _clock.GetUtcNow() + _timings.DuplicateWait;

        while (true)
        {
            BillingClaim? claim = null;
            var held = await _claims.FindAsync(reference);
            if (held is null)
            {
                claim = await _claims.TryClaimAsync(reference, BillingClaimKind.Customer, NewLease());
            }
            else if (!IsInProgress(held))
            {
                var customerId = await WithinReadBudget(token => _gateway.FindCustomerAsync(reference, token), CancellationToken.None);
                if (customerId is not null)
                {
                    if (held.Status != BillingClaimStatus.Completed)
                    {
                        await _claims.CompleteAsync(held, customerId.Value);
                    }

                    return customerId.Value;
                }

                if (held.IsLeaseExpired(_clock.GetUtcNow()))
                {
                    claim = await TryTakeOverAsync(held);
                }
                else if (held.Status == BillingClaimStatus.Unknown)
                {
                    throw AccountNotReady();
                }
            }

            if (claim is not null)
            {
                return await CreateCustomerAsync(claim, userName);
            }

            if (_clock.GetUtcNow() >= deadline)
            {
                throw AccountNotReady();
            }

            await Task.Delay(_timings.DuplicatePollInterval, CancellationToken.None);
        }
    }

    private async Task<int> CreateCustomerAsync(BillingClaim claim, string userName)
    {
        int customerId;
        try
        {
            customerId = await _gateway.CreateCustomerAsync(ToCustomer(claim.Reference, userName));
        }
        catch (BillingException ex) when (ex.Failure == BillingFailure.OutcomeUnknown)
        {
            await _claims.MarkUnknownAsync(claim);
            _logger.LogWarning("Outcome of creating customer {Reference} is unknown; it will be settled later.", claim.Reference);
            throw AccountNotReady(ex);
        }
        catch (BillingException)
        {
            await _claims.ReleaseAsync(claim);
            throw;
        }

        await RecordCompletionAsync(claim, customerId);
        _logger.LogInformation("Billing customer {Reference} created with id {CustomerId}.", claim.Reference, customerId);
        return customerId;
    }

    // The record exists by now. Failing the request over our own bookkeeping would tell the shopper the
    // opposite; an uncompleted claim is settled later from the billing system.
    private async Task RecordCompletionAsync(BillingClaim claim, int providerId)
    {
        try
        {
            await _claims.CompleteAsync(claim, providerId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Billing claim {Reference} could not be marked completed: {Reason}", claim.Reference, ex.Message);
        }
    }

    private async Task<BillingClaim?> TryTakeOverAsync(BillingClaim abandoned)
    {
        if (!await _claims.TryTakeOverAsync(abandoned, NewLease()))
        {
            return null;
        }

        _logger.LogWarning("Took over abandoned billing claim {Reference}.", abandoned.Reference);
        return abandoned;
    }

    private async Task<int?> FindProviderIdAsync(BillingClaim claim, CancellationToken cancellationToken) =>
        claim.Kind == BillingClaimKind.Customer
            ? await _gateway.FindCustomerAsync(claim.Reference, cancellationToken)
            : (await _gateway.FindSubscriptionAsync(claim.Reference, cancellationToken))?.Id;

    private async Task<T> WithinReadBudget<T>(Func<CancellationToken, Task<T>> read, CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(_timings.ReadBudget);
        try
        {
            return await read(budget.Token);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new BillingException(BillingFailure.Unavailable, "The billing system is taking too long to answer. Please try again.", ex);
        }
    }

    private bool IsInProgress(BillingClaim claim) =>
        claim.Status == BillingClaimStatus.Pending && !claim.IsLeaseExpired(_clock.GetUtcNow());

    private DateTimeOffset NewLease() => _clock.GetUtcNow() + _timings.ClaimLease;

    private static BillingException AccountNotReady(Exception? innerException = null) =>
        new(BillingFailure.Unavailable,
            "Your billing account could not be set up yet, so you have not been subscribed. It is safe to try again shortly.",
            innerException);

    // eShopOnWeb user names are e-mail addresses and it stores no personal name, but a billing customer needs one.
    private static NewBillingCustomer ToCustomer(string reference, string userName)
    {
        var email = userName.Trim();
        return new NewBillingCustomer(reference, email.Split('@')[0], "eShopOnWeb", email);
    }
}

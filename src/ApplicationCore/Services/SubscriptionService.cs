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

/// <param name="ClaimWait">How long a second request waits for the first one before giving up.</param>
/// <param name="ClaimPollInterval">Delay between attempts to take a held claim.</param>
/// <param name="InFlightExpiry">Age after which an in-flight claim is considered abandoned. Must exceed the longest possible request.</param>
/// <param name="SettleWindow">How long an unconfirmed create is given to appear at the provider before another is allowed.</param>
public record SubscriptionTiming(TimeSpan ClaimWait, TimeSpan ClaimPollInterval, TimeSpan InFlightExpiry, TimeSpan SettleWindow)
{
    public static SubscriptionTiming Default { get; } = new(
        TimeSpan.FromSeconds(15), TimeSpan.FromMilliseconds(250), TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(2));
}

/// <summary>
/// Subscribes shoppers without ever creating a second customer or a second live subscription to a plan:
/// claim, then call the provider, then release.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private readonly ISubscriptionBillingGateway _billing;
    private readonly ISubscriptionClaimStore _claims;
    private readonly IAppLogger<SubscriptionService> _logger;
    private readonly TimeProvider _time;
    private readonly SubscriptionTiming _timing;

    public SubscriptionService(ISubscriptionBillingGateway billing,
        ISubscriptionClaimStore claims,
        IAppLogger<SubscriptionService> logger,
        TimeProvider time,
        SubscriptionTiming? timing = null)
    {
        _billing = billing;
        _claims = claims;
        _logger = logger;
        _time = time;
        _timing = timing ?? SubscriptionTiming.Default;
    }

    public Task<PlanCatalog> GetPlansAsync(CancellationToken cancellationToken = default) =>
        _billing.ListPlansAsync(cancellationToken);

    public async Task<IReadOnlyList<CustomerSubscription>> GetSubscriptionsAsync(Shopper shopper,
        CancellationToken cancellationToken = default)
    {
        // A read never creates the customer: no customer simply means no subscriptions.
        var customerId = await _billing.FindCustomerIdAsync(shopper.Reference, cancellationToken);
        if (customerId is null)
        {
            return Array.Empty<CustomerSubscription>();
        }

        var subscriptions = await _billing.ListSubscriptionsAsync(customerId.Value, cancellationToken);
        return subscriptions.OrderByDescending(s => s.CreatedAt).ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(Shopper shopper, string planHandle,
        CancellationToken cancellationToken = default)
    {
        // Only a plan this application offers may be subscribed to; checked before anything is written.
        var catalog = await _billing.ListPlansAsync(cancellationToken);
        var plan = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase))
                   ?? throw new PlanNotFoundException(planHandle, catalog.Truncated);

        var claim = await AcquireClaimAsync(shopper.Reference, plan.Handle, cancellationToken);
        if (claim is null)
        {
            _logger.LogWarning("Subscribe by user {UserId} is waiting on an earlier unconfirmed request", shopper.UserId);
            return new SubscribeResult(SubscribeOutcome.PendingConfirmation, null);
        }

        var keepClaim = false;
        try
        {
            var customerId = await EnsureCustomerAsync(shopper, cancellationToken);

            var existing = await FindLiveSubscriptionAsync(customerId, plan.Handle, cancellationToken);
            if (existing is not null)
            {
                _logger.LogInformation("User {UserId} already holds subscription {SubscriptionId} to {PlanHandle}",
                    shopper.UserId, existing.Id ?? 0, plan.Handle);
                return new SubscribeResult(SubscribeOutcome.AlreadySubscribed, existing);
            }

            try
            {
                var created = await _billing.CreateSubscriptionAsync(customerId, plan.Handle, claim.AttemptReference);
                _logger.LogInformation("User {UserId} subscribed to {PlanHandle}: subscription {SubscriptionId}, customer {CustomerId}, attempt {AttemptReference}",
                    shopper.UserId, plan.Handle, created.Id ?? 0, customerId, claim.AttemptReference);
                return new SubscribeResult(SubscribeOutcome.Created, created);
            }
            catch (BillingException ex) when (ex.Kind == BillingErrorKind.OutcomeUnknown)
            {
                var settled = await TrySettleAsync(claim.AttemptReference, customerId, plan.Handle);
                if (settled is not null)
                {
                    _logger.LogWarning("Create of attempt {AttemptReference} got no answer but had succeeded as subscription {SubscriptionId}",
                        claim.AttemptReference, settled.Id ?? 0);
                    return new SubscribeResult(SubscribeOutcome.Created, settled);
                }

                keepClaim = true;
                await MarkUnknownAsync(claim);
                _logger.LogError(ex, "Outcome of subscription attempt {AttemptReference} for user {UserId} is unknown",
                    claim.AttemptReference, shopper.UserId);
                return new SubscribeResult(SubscribeOutcome.PendingConfirmation, null);
            }
        }
        finally
        {
            if (!keepClaim)
            {
                await ReleaseQuietlyAsync(claim);
            }
        }
    }

    /// <summary>
    /// Takes the user's claim. Returns null when an earlier create is still unconfirmed and too recent to repeat.
    /// </summary>
    private async Task<SubscriptionClaim?> AcquireClaimAsync(string userKey, string planHandle,
        CancellationToken cancellationToken)
    {
        var deadline = _time.GetUtcNow() + _timing.ClaimWait;
        while (true)
        {
            var now = _time.GetUtcNow();
            var claim = new SubscriptionClaim(userKey, planHandle, now);
            if (await _claims.TryAddAsync(claim, cancellationToken))
            {
                return claim;
            }

            var held = await _claims.FindAsync(userKey, cancellationToken);
            if (held is not null)
            {
                var age = now - held.ClaimedAt;
                var busy = held.Status == SubscriptionClaimStatus.InFlight && age < _timing.InFlightExpiry;
                if (!busy)
                {
                    // Abandoned by a request that died, or left behind by a write that was never confirmed.
                    if (held.Status == SubscriptionClaimStatus.Unknown && age < _timing.SettleWindow
                        && await _billing.FindSubscriptionAsync(held.AttemptReference, cancellationToken) is null)
                    {
                        return null;
                    }

                    var expectedVersion = held.Version;
                    held.TakeOver(planHandle, now);
                    if (await _claims.TryUpdateAsync(held, expectedVersion, cancellationToken))
                    {
                        return held;
                    }
                }
            }

            if (now >= deadline)
            {
                _logger.LogWarning("Gave up waiting for a held subscription claim");
                throw new SubscriptionInProgressException();
            }

            await Task.Delay(_timing.ClaimPollInterval, _time, cancellationToken);
        }
    }

    private async Task<int> EnsureCustomerAsync(Shopper shopper, CancellationToken cancellationToken)
    {
        var customerId = await _billing.FindCustomerIdAsync(shopper.Reference, cancellationToken);
        if (customerId is not null)
        {
            return customerId.Value;
        }

        try
        {
            return await _billing.CreateCustomerAsync(shopper);
        }
        catch (BillingException ex) when (ex.Kind is BillingErrorKind.Rejected or BillingErrorKind.OutcomeUnknown)
        {
            // Either the reference is already taken or the create may have landed: reading it again settles both.
            var found = await _billing.FindCustomerIdAsync(shopper.Reference, CancellationToken.None);
            if (found is not null)
            {
                return found.Value;
            }

            if (ex.Kind == BillingErrorKind.OutcomeUnknown)
            {
                // The reference is unique at the provider, so a retry cannot create a second customer.
                throw new BillingException(BillingErrorKind.Unavailable,
                    "The billing provider did not confirm the customer record. Please try again.", ex);
            }

            throw;
        }
    }

    private async Task<CustomerSubscription?> FindLiveSubscriptionAsync(int customerId, string planHandle,
        CancellationToken cancellationToken)
    {
        var subscriptions = await _billing.ListSubscriptionsAsync(customerId, cancellationToken);
        return subscriptions.FirstOrDefault(s =>
            s.IsLive && string.Equals(s.PlanHandle, planHandle, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<CustomerSubscription?> TrySettleAsync(string attemptReference, int customerId, string planHandle)
    {
        try
        {
            return await _billing.FindSubscriptionAsync(attemptReference, CancellationToken.None)
                   ?? await FindLiveSubscriptionAsync(customerId, planHandle, CancellationToken.None);
        }
        catch (BillingException ex)
        {
            _logger.LogError(ex, "Could not re-read subscription attempt {AttemptReference}", attemptReference);
            return null;
        }
    }

    private async Task MarkUnknownAsync(SubscriptionClaim claim)
    {
        var expectedVersion = claim.Version;
        claim.MarkUnknown(_time.GetUtcNow());
        try
        {
            await _claims.TryUpdateAsync(claim, expectedVersion, CancellationToken.None);
        }
        catch (Exception ex)
        {
            // The claim stays in flight and expires; the next request re-reads the provider before creating.
            _logger.LogError(ex, "Could not mark subscription attempt {AttemptReference} as unconfirmed", claim.AttemptReference);
        }
    }

    private async Task ReleaseQuietlyAsync(SubscriptionClaim claim)
    {
        try
        {
            await _claims.ReleaseAsync(claim, CancellationToken.None);
        }
        catch (Exception ex)
        {
            // Must not replace the result or the error of the request; the claim expires on its own.
            _logger.LogError(ex, "Could not release the subscription claim for attempt {AttemptReference}", claim.AttemptReference);
        }
    }
}

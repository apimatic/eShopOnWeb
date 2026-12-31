using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

public class SubscriptionServiceTimings
{
    /// <summary>How long a request waits for another one for the same shopper to finish.</summary>
    public TimeSpan ClaimWait { get; init; } = TimeSpan.FromSeconds(10);

    public TimeSpan ClaimPollInterval { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// After this long a running claim is treated as abandoned. It must exceed the longest time the
    /// gateway can spend on one subscribe.
    /// </summary>
    public TimeSpan AbandonedAfter { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>How long an unconfirmed create blocks another attempt while it cannot be found.</summary>
    public TimeSpan UnknownOutcomeHold { get; init; } = TimeSpan.FromMinutes(2);
}

public class SubscriptionService : ISubscriptionService
{
    private const string LastNamePlaceholder = "Shopper";

    private readonly IBillingGateway _billing;
    private readonly ISubscriptionClaimStore _claims;
    private readonly IAppLogger<SubscriptionService> _logger;
    private readonly TimeProvider _clock;
    private readonly SubscriptionServiceTimings _timings;

    public SubscriptionService(IBillingGateway billing,
        ISubscriptionClaimStore claims,
        IAppLogger<SubscriptionService> logger,
        TimeProvider clock,
        SubscriptionServiceTimings? timings = null)
    {
        _billing = billing;
        _claims = claims;
        _logger = logger;
        _clock = clock;
        _timings = timings ?? new SubscriptionServiceTimings();
    }

    public Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken) =>
        _billing.GetPlansAsync(cancellationToken);

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(Shopper shopper,
        CancellationToken cancellationToken)
    {
        var customerId = await _billing.FindCustomerIdAsync(shopper.BillingReference, cancellationToken);
        if (customerId is null)
        {
            return Array.Empty<CustomerSubscription>();
        }

        var subscriptions = await _billing.ListSubscriptionsAsync(customerId.Value, cancellationToken);
        return subscriptions
            .OrderByDescending(s => s.IsLive)
            .ThenByDescending(s => s.CreatedAt)
            .ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(Shopper shopper, string planHandle,
        CancellationToken cancellationToken)
    {
        // The plan must be one this store offers before anything is written to the billing provider.
        var catalog = await _billing.GetPlansAsync(cancellationToken);
        var plan = catalog.Plans.FirstOrDefault(p => SameHandle(p.Handle, planHandle))
            ?? throw new BillingException(BillingFailure.UnknownPlan, "No such subscription plan.");

        var claim = await AcquireClaimAsync(shopper.BillingReference, plan.Handle, cancellationToken);
        var keepClaim = false;
        try
        {
            var customerId = await EnsureCustomerAsync(shopper, cancellationToken);

            var existing = await FindLiveSubscriptionAsync(customerId, plan.Handle, cancellationToken);
            if (existing is not null)
            {
                return new SubscribeResult(existing, Created: false);
            }

            // Stored before the create, so there is something to search for if the response is lost.
            var reference = $"{shopper.BillingReference}:{plan.Handle}:{claim.Token:N}";
            claim.RecordSubscriptionReference(reference);
            if (!await _claims.TryUpdateAsync(claim, cancellationToken))
            {
                throw InProgress();
            }

            // From here until the outcome is known, the provider may hold a subscription.
            keepClaim = true;
            try
            {
                var created = await _billing.CreateSubscriptionAsync(customerId, plan.Handle, reference);
                keepClaim = false;
                _logger.LogInformation("Subscription {SubscriptionId} created for billing customer {CustomerId} on plan {PlanHandle} in state {State} (attempt {Attempt}).",
                    created.Id, customerId, plan.Handle, created.State ?? "unknown", claim.Token);
                return new SubscribeResult(created, Created: true);
            }
            catch (BillingException ex) when (ex.Failure != BillingFailure.OutcomeUnknown)
            {
                keepClaim = false;
                throw;
            }
            catch (BillingException)
            {
                var found = await TryConfirmAsync(customerId, plan.Handle, reference);
                if (found is null)
                {
                    claim.MarkOutcomeUnknown(_clock.GetUtcNow());
                    await _claims.TryUpdateAsync(claim, CancellationToken.None);
                    _logger.LogWarning("Outcome of subscription attempt {Attempt} on plan {PlanHandle} for billing customer {CustomerId} is unknown.",
                        claim.Token, plan.Handle, customerId);
                    throw;
                }

                keepClaim = false;
                return new SubscribeResult(found, Created: true);
            }
        }
        finally
        {
            if (!keepClaim)
            {
                await _claims.TryRemoveAsync(claim.ShopperReference, claim.Token, CancellationToken.None);
            }
        }
    }

    private async Task<SubscriptionClaim> AcquireClaimAsync(string shopperReference, string planHandle,
        CancellationToken cancellationToken)
    {
        var giveUpAt = _clock.GetUtcNow() + _timings.ClaimWait;
        while (true)
        {
            var claim = new SubscriptionClaim(shopperReference, planHandle, _clock.GetUtcNow());
            if (await _claims.TryAddAsync(claim, cancellationToken))
            {
                return claim;
            }

            var held = await _claims.FindAsync(shopperReference, cancellationToken);
            if (held is not null && await TryClearAsync(held, cancellationToken))
            {
                continue;
            }

            if (_clock.GetUtcNow() >= giveUpAt)
            {
                _logger.LogWarning("Gave up waiting for another subscription request (attempt {Attempt}).",
                    held?.Token ?? Guid.Empty);
                throw InProgress();
            }

            await Task.Delay(_timings.ClaimPollInterval, _clock, cancellationToken);
        }
    }

    /// <summary>
    /// Removes a claim left behind by an earlier request, when that is safe. Returns false for a claim
    /// whose owner is still running.
    /// </summary>
    private async Task<bool> TryClearAsync(SubscriptionClaim held, CancellationToken cancellationToken)
    {
        var age = _clock.GetUtcNow() - held.ClaimedAt;
        if (!held.OutcomeUnknown)
        {
            return age >= _timings.AbandonedAfter
                && await _claims.TryRemoveAsync(held.ShopperReference, held.Token, cancellationToken);
        }

        // Once the hold has passed the claim is dropped: the subscribe flow reads the shopper's
        // subscriptions again before creating, so a create that did land is still found.
        if (age < _timings.UnknownOutcomeHold)
        {
            var found = held.SubscriptionReference is null
                ? null
                : await _billing.FindSubscriptionAsync(held.SubscriptionReference, cancellationToken);
            if (found is null)
            {
                throw new BillingException(BillingFailure.OutcomeUnknown,
                    "An earlier subscription request has not been confirmed yet. Check your subscriptions shortly before trying again.");
            }
        }

        return await _claims.TryRemoveAsync(held.ShopperReference, held.Token, cancellationToken);
    }

    private async Task<int> EnsureCustomerAsync(Shopper shopper, CancellationToken cancellationToken)
    {
        var existing = await _billing.FindCustomerIdAsync(shopper.BillingReference, cancellationToken);
        if (existing is not null)
        {
            return existing.Value;
        }

        var localPart = shopper.Email.Split('@')[0];
        var customer = new NewBillingCustomer(shopper.BillingReference,
            shopper.Email,
            string.IsNullOrWhiteSpace(localPart) ? LastNamePlaceholder : localPart,
            LastNamePlaceholder);
        try
        {
            var id = await _billing.CreateCustomerAsync(customer);
            _logger.LogInformation("Billing customer {CustomerId} created.", id);
            return id;
        }
        catch (BillingException ex) when (ex.Failure is BillingFailure.OutcomeUnknown or BillingFailure.Rejected)
        {
            // Either the create may have landed, or the reference is already taken. The provider allows
            // one customer per reference, so reading it back settles both.
            var found = await _billing.FindCustomerIdAsync(shopper.BillingReference, CancellationToken.None);
            if (found is null)
            {
                throw;
            }

            return found.Value;
        }
    }

    private async Task<CustomerSubscription?> FindLiveSubscriptionAsync(int customerId, string planHandle,
        CancellationToken cancellationToken)
    {
        var subscriptions = await _billing.ListSubscriptionsAsync(customerId, cancellationToken);
        return subscriptions.FirstOrDefault(s => s.IsLive && SameHandle(s.PlanHandle, planHandle));
    }

    /// <summary>Looks for a subscription whose create response was lost. Null means still unknown.</summary>
    private async Task<CustomerSubscription?> TryConfirmAsync(int customerId, string planHandle, string reference)
    {
        try
        {
            return await _billing.FindSubscriptionAsync(reference, CancellationToken.None)
                ?? await FindLiveSubscriptionAsync(customerId, planHandle, CancellationToken.None);
        }
        catch (BillingException ex)
        {
            _logger.LogWarning("Could not confirm a subscription create: {Reason}", ex.Failure);
            return null;
        }
    }

    private static bool SameHandle(string? left, string? right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static BillingException InProgress() => new(BillingFailure.InProgress,
        "A subscription request for your account is already being processed. Try again in a moment.");
}

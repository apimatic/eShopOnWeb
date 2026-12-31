using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// Subscription use cases. The billing system is the record of who is subscribed to what; the only
/// thing kept locally is a short-lived claim that stops concurrent requests creating duplicates.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    /// <summary>Longest one API request may spend talking to the billing system.</summary>
    private static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(30);

    /// <summary>Extra time to find out what happened to a write that failed part-way.</summary>
    private static readonly TimeSpan SettleBudget = TimeSpan.FromSeconds(10);

    /// <summary>An in-progress claim older than this belongs to a request that died.</summary>
    private static readonly TimeSpan InProgressLease = TimeSpan.FromMinutes(2);

    /// <summary>How long an unconfirmed write is given to show up before a new attempt is allowed.</summary>
    private static readonly TimeSpan UnknownGrace = TimeSpan.FromMinutes(1);

    private readonly IBillingGateway _billing;
    private readonly ISubscriptionClaimStore _claims;
    private readonly IAppLogger<SubscriptionService> _logger;
    private readonly TimeProvider _clock;

    public SubscriptionService(IBillingGateway billing,
        ISubscriptionClaimStore claims,
        IAppLogger<SubscriptionService> logger,
        TimeProvider? clock = null)
    {
        _billing = billing;
        _claims = claims;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    public Task<SubscriptionPlanCatalog> GetPlansAsync(CancellationToken cancellationToken) =>
        ReadWithinBudgetAsync(_billing.ListPlansAsync, cancellationToken);

    public Task<IReadOnlyList<CustomerSubscription>> GetSubscriptionsAsync(string subscriberReference,
        CancellationToken cancellationToken) =>
        ReadWithinBudgetAsync<IReadOnlyList<CustomerSubscription>>(async token =>
        {
            // Reading never creates a customer: no customer simply means no subscriptions.
            var customerId = await _billing.FindCustomerIdAsync(subscriberReference, token);
            if (customerId is null)
            {
                return Array.Empty<CustomerSubscription>();
            }

            var subscriptions = await _billing.ListSubscriptionsAsync(customerId.Value, token);
            return subscriptions.OrderByDescending(s => s.CreatedAt).ToList();
        }, cancellationToken);

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle,
        CancellationToken cancellationToken)
    {
        // The plan must be one we offer; checked before anything is claimed or written.
        var catalog = await GetPlansAsync(cancellationToken);
        var plan = catalog.Plans.FirstOrDefault(p =>
            string.Equals(p.Handle, planHandle?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (plan is null)
        {
            throw new BillingException(BillingErrorKind.UnknownPlan,
                "That plan is not available. Use GET /api/subscription-plans to see the plans on offer.");
        }

        // From here on a client that disconnects must not abandon a half-finished subscribe.
        using var budget = new CancellationTokenSource(RequestBudget);

        try
        {
            var claim = await AcquireClaimAsync(subscriber.Reference, budget.Token);
            var outcomeUnknown = false;
            try
            {
                return await SubscribeClaimedAsync(subscriber, plan, catalog, claim.SubscriptionReference, budget.Token);
            }
            catch (BillingException ex) when (ex.OutcomeUnknown)
            {
                outcomeUnknown = true;
                throw;
            }
            finally
            {
                await FinishClaimAsync(claim, outcomeUnknown);
            }
        }
        catch (OperationCanceledException ex) when (budget.IsCancellationRequested)
        {
            throw TimedOut(ex);
        }
    }

    private async Task<SubscribeResult> SubscribeClaimedAsync(Subscriber subscriber, SubscriptionPlan plan,
        SubscriptionPlanCatalog catalog, string subscriptionReference, CancellationToken token)
    {
        var customerId = await EnsureCustomerAsync(subscriber, token);

        var offeredHandles = catalog.Plans.Select(p => p.Handle).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var live = (await _billing.ListSubscriptionsAsync(customerId, token))
            .Where(s => s.IsLive)
            .Where(s => string.Equals(s.ProductFamilyHandle, catalog.ProductFamilyHandle, StringComparison.OrdinalIgnoreCase)
                || (s.PlanHandle is not null && offeredHandles.Contains(s.PlanHandle)))
            .ToList();

        var samePlan = live.FirstOrDefault(s =>
            string.Equals(s.PlanHandle, plan.Handle, StringComparison.OrdinalIgnoreCase));
        if (samePlan is not null)
        {
            return new SubscribeResult(samePlan, AlreadySubscribed: true);
        }

        if (live.Count > 0)
        {
            throw new BillingException(BillingErrorKind.Conflict,
                $"You already have a subscription to {live[0].PlanName ?? live[0].PlanHandle} ({live[0].State}). " +
                "Changing plans is not supported yet.");
        }

        var created = await CreateSubscriptionAsync(customerId, plan.Handle, subscriptionReference, token);
        _logger.LogInformation("Created billing subscription {SubscriptionId} on plan {PlanHandle} for customer {CustomerId}",
            created.Id, plan.Handle, customerId);

        return new SubscribeResult(created, AlreadySubscribed: false);
    }

    private async Task<int> EnsureCustomerAsync(Subscriber subscriber, CancellationToken token)
    {
        var existing = await _billing.FindCustomerIdAsync(subscriber.Reference, token);
        if (existing is not null)
        {
            return existing.Value;
        }

        try
        {
            var created = await _billing.CreateCustomerAsync(subscriber, token);
            _logger.LogInformation("Created billing customer {CustomerId}", created);
            return created;
        }
        catch (BillingException ex) when (ex.Kind == BillingErrorKind.Rejected)
        {
            // The reference is unique per customer, so a refusal can mean someone else just created it.
            var raced = await _billing.FindCustomerIdAsync(subscriber.Reference, token);
            if (raced is null)
            {
                throw;
            }

            return raced.Value;
        }
        catch (BillingException ex) when (ex.OutcomeUnknown)
        {
            var settled = await TrySettleAsync(t => _billing.FindCustomerIdAsync(subscriber.Reference, t));
            if (settled is null)
            {
                throw;
            }

            return settled.Value;
        }
    }

    private async Task<CustomerSubscription> CreateSubscriptionAsync(int customerId, string planHandle,
        string subscriptionReference, CancellationToken token)
    {
        try
        {
            return await _billing.CreateSubscriptionAsync(customerId, planHandle, subscriptionReference, token);
        }
        catch (BillingException ex) when (ex.OutcomeUnknown)
        {
            var settled = await TrySettleAsync(t => _billing.FindSubscriptionAsync(subscriptionReference, t));
            if (settled is null)
            {
                _logger.LogWarning("Outcome of creating subscription {SubscriptionReference} for customer {CustomerId} is unknown",
                    subscriptionReference, customerId);
                throw;
            }

            return settled;
        }
    }

    /// <summary>Re-reads the billing system after a write failed part-way; null when still not known.</summary>
    private async Task<T?> TrySettleAsync<T>(Func<CancellationToken, Task<T>> read)
    {
        using var budget = new CancellationTokenSource(SettleBudget);
        try
        {
            return await read(budget.Token);
        }
        catch (Exception ex) when (ex is BillingException or OperationCanceledException)
        {
            _logger.LogWarning("Could not confirm the outcome of a billing write: {Error}", ex.Message);
            return default;
        }
    }

    private async Task<SubscriptionClaim> AcquireClaimAsync(string subscriberReference, CancellationToken token)
    {
        var claimKey = $"subscribe:{subscriberReference}";
        var newReference = $"eshop-{Guid.NewGuid():N}";

        // Two passes: the holder may release the claim between our insert and our read of it.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var claim = new SubscriptionClaim(claimKey, newReference, _clock.GetUtcNow());
            if (await _claims.TryAddAsync(claim, token))
            {
                return claim;
            }

            var held = await _claims.GetAsync(claimKey, token);
            if (held is null)
            {
                continue;
            }

            var age = _clock.GetUtcNow() - held.UpdatedAt;
            if (held.Status == SubscriptionClaimStatus.InProgress && age < InProgressLease)
            {
                break;
            }

            // The previous request ended without a known outcome. If its subscription exists, the
            // normal flow will find it; if not, wait out the grace period before creating another.
            if (held.Status == SubscriptionClaimStatus.Unknown && age < UnknownGrace
                && await _billing.FindSubscriptionAsync(held.SubscriptionReference, token) is null)
            {
                throw new BillingException(BillingErrorKind.Unavailable,
                    "Your previous subscribe request is still being confirmed. " +
                    "Check GET /api/my-subscriptions and try again in a minute.");
            }

            var expectedVersion = held.Version;
            held.Restart(newReference, _clock.GetUtcNow());
            if (await _claims.TryUpdateAsync(held, expectedVersion, token))
            {
                return held;
            }

            break;
        }

        throw new BillingException(BillingErrorKind.Conflict,
            "A subscribe request for your account is already in progress.");
    }

    private async Task FinishClaimAsync(SubscriptionClaim claim, bool outcomeUnknown)
    {
        // Deliberately not tied to the request budget: the claim must be settled even after a timeout.
        try
        {
            if (outcomeUnknown)
            {
                var expectedVersion = claim.Version;
                claim.MarkUnknown(_clock.GetUtcNow());
                await _claims.TryUpdateAsync(claim, expectedVersion, CancellationToken.None);
            }
            else
            {
                await _claims.ReleaseAsync(claim, CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            // Must not replace the result of the subscribe itself. The claim lapses after its lease.
            _logger.LogWarning("Could not settle subscription claim {SubscriptionReference}: {Error}",
                claim.SubscriptionReference, ex.Message);
        }
    }

    private async Task<T> ReadWithinBudgetAsync<T>(Func<CancellationToken, Task<T>> read,
        CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(RequestBudget);
        try
        {
            return await read(budget.Token);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw TimedOut(ex);
        }
    }

    private BillingException TimedOut(Exception cause)
    {
        _logger.LogWarning("Gave up on the billing system after the request budget: {Error}", cause.Message);
        return new BillingException(BillingErrorKind.Unavailable, "The billing system did not respond in time.", innerException: cause);
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// Subscription use cases. The billing system is the only store: nothing is persisted locally,
/// so the answers stay correct across restarts and after changes made in the billing system.
/// </summary>
/// <remarks>
/// Subscribing is idempotent per shopper and plan:
/// <list type="bullet">
/// <item>within one process, requests for the same shopper are serialized and the existing
/// subscription is returned;</item>
/// <item>across processes, both the customer and the subscription carry a unique reference, so
/// the billing system refuses the second create and we return what the first one made.</item>
/// </list>
/// </remarks>
public class SubscriptionService : ISubscriptionService
{
    // How long to wait between looks when a write may have succeeded without us hearing about it.
    private static readonly TimeSpan[] ReconcileDelays =
    {
        TimeSpan.Zero, TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(1500)
    };

    private readonly IBillingGateway _billing;
    private readonly KeyedLock _locks;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(IBillingGateway billing, KeyedLock locks, IAppLogger<SubscriptionService> logger)
    {
        _billing = billing;
        _locks = locks;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var plans = await _billing.ListPlansAsync(cancellationToken);
        return plans.OrderBy(plan => plan.PriceInCents).ThenBy(plan => plan.Name).ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle,
        CancellationToken cancellationToken = default)
    {
        Guard.Against.Null(subscriber, nameof(subscriber));
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));

        // Only plans from the configured catalog can be subscribed to.
        var plans = await _billing.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new SubscriptionPlanNotFoundException(planHandle);

        using var _ = await _locks.AcquireAsync(subscriber.Reference, cancellationToken);

        var customer = await EnsureCustomerAsync(subscriber, cancellationToken);
        var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken);

        var existing = FindHeld(subscriptions, plan.Handle);
        if (existing is not null)
        {
            return new SubscribeResult(existing, Created: false);
        }

        // Derived from billing state: concurrent callers compute the same value, and it changes
        // once the shopper has a newer subscription, so re-subscribing after a cancel works.
        var latestId = subscriptions.Select(s => s.Id).DefaultIfEmpty(0).Max();
        var reference = $"{subscriber.Reference}:{plan.Handle}:{latestId}";

        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            // Not cancellable: once sent, abandoning the call would leave the outcome unknown.
            var created = await _billing.CreateSubscriptionAsync(customer.Id, plan.Handle, reference, CancellationToken.None);
            _logger.LogInformation("Created subscription {SubscriptionId} on plan {PlanHandle} for billing customer {CustomerId}",
                created.Id, plan.Handle, customer.Id);
            return new SubscribeResult(created, Created: true);
        }
        catch (BillingException ex) when (ex is BillingRejectedException or BillingUnavailableException)
        {
            var winner = await ReconcileAsync(
                async () => FindHeld(await _billing.ListSubscriptionsAsync(customer.Id), plan.Handle), ex);
            if (winner is null) throw;

            _logger.LogWarning("Create failed for billing customer {CustomerId} but subscription {SubscriptionId} exists",
                customer.Id, winner.Id);
            return new SubscribeResult(winner, Created: false);
        }
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(Subscriber subscriber,
        CancellationToken cancellationToken = default)
    {
        Guard.Against.Null(subscriber, nameof(subscriber));

        var customer = await _billing.FindCustomerByReferenceAsync(subscriber.Reference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<CustomerSubscription>();
        }

        var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id).ToList();
    }

    private async Task<BillingCustomer> EnsureCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        var customer = await _billing.FindCustomerByReferenceAsync(subscriber.Reference, cancellationToken);
        if (customer is not null) return customer;

        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            return await _billing.CreateCustomerAsync(subscriber, CancellationToken.None);
        }
        catch (BillingException ex) when (ex is BillingRejectedException or BillingUnavailableException)
        {
            // References are unique per site, so someone else may have just created this customer.
            var winner = await ReconcileAsync(() => _billing.FindCustomerByReferenceAsync(subscriber.Reference), ex);
            if (winner is null) throw;
            return winner;
        }
    }

    private static CustomerSubscription? FindHeld(IEnumerable<CustomerSubscription> subscriptions, string planHandle) =>
        subscriptions
            .Where(s => !s.HasEnded && string.Equals(s.PlanHandle, planHandle, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(s => s.Id)
            .FirstOrDefault();

    private static async Task<T?> ReconcileAsync<T>(Func<Task<T?>> lookup, BillingException failure) where T : class
    {
        // A refusal is a definite answer, so one look is enough to spot a concurrent winner.
        var attempts = failure is BillingRejectedException ? 1 : ReconcileDelays.Length;

        for (var attempt = 0; attempt < attempts; attempt++)
        {
            await Task.Delay(ReconcileDelays[attempt]);
            try
            {
                var found = await lookup();
                if (found is not null) return found;
            }
            catch (BillingException)
            {
                // Keep trying; the original failure is what gets reported.
            }
        }

        return null;
    }
}

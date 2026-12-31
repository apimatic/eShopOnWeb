using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// Subscription use cases. The billing system is the only store: nothing is mirrored locally.
/// </summary>
/// <remarks>
/// Duplicate protection has two layers. A per-user lock serializes requests handled by this
/// process. Across processes, the billing system's unique customer and subscription references
/// make the second writer fail, after which it adopts the first writer's record.
/// Writes deliberately ignore the caller's cancellation token, so that a client disconnecting
/// cannot abandon a signup halfway.
/// </remarks>
public class SubscriptionService : ISubscriptionService
{
    private readonly IBillingGateway _billing;
    private readonly KeyedAsyncLock _subscriberLock;

    public SubscriptionService(IBillingGateway billing, KeyedAsyncLock subscriberLock)
    {
        _billing = billing;
        _subscriberLock = subscriberLock;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var plans = await _billing.ListPlansAsync(cancellationToken);

        return plans.OrderBy(p => p.PriceInCents).ThenBy(p => p.Name, StringComparer.Ordinal).ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle,
        CancellationToken cancellationToken)
    {
        // Only plans in the configured product family may be subscribed to.
        var plans = await _billing.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase))
            ?? throw new SubscriptionPlanNotFoundException(planHandle);

        using var _ = await _subscriberLock.AcquireAsync(subscriber.Reference, cancellationToken);

        var customerId = await EnsureCustomerAsync(subscriber, cancellationToken);
        var subscriptions = await _billing.ListSubscriptionsAsync(customerId, cancellationToken);

        var current = FindCurrent(subscriptions, plan.Handle);
        if (current is not null)
        {
            return new SubscribeResult(current, Created: false);
        }

        var reference = NextReference(subscriber, plan.Handle, subscriptions);
        try
        {
            var created = await _billing.CreateSubscriptionAsync(customerId, plan.Handle, reference,
                CancellationToken.None);

            return new SubscribeResult(created, Created: true);
        }
        catch (BillingException ex) when (ex is BillingRejectedException or BillingUnavailableException)
        {
            // Another process may have won the race, or the response was lost after the write.
            var winner = FindCurrent(await _billing.ListSubscriptionsAsync(customerId, CancellationToken.None),
                plan.Handle);
            if (winner is null)
            {
                throw;
            }

            return new SubscribeResult(winner, Created: false);
        }
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(Subscriber subscriber,
        CancellationToken cancellationToken)
    {
        var customerId = await _billing.FindCustomerIdAsync(subscriber.Reference, cancellationToken);
        if (customerId is null)
        {
            return Array.Empty<CustomerSubscription>();
        }

        var subscriptions = await _billing.ListSubscriptionsAsync(customerId.Value, cancellationToken);

        return subscriptions.OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id).ToList();
    }

    private async Task<int> EnsureCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        var existing = await _billing.FindCustomerIdAsync(subscriber.Reference, cancellationToken);
        if (existing is not null)
        {
            return existing.Value;
        }

        try
        {
            return await _billing.CreateCustomerAsync(subscriber, CancellationToken.None);
        }
        catch (BillingRejectedException)
        {
            var winner = await _billing.FindCustomerIdAsync(subscriber.Reference, CancellationToken.None);
            if (winner is null)
            {
                throw;
            }

            return winner.Value;
        }
    }

    private static CustomerSubscription? FindCurrent(IEnumerable<CustomerSubscription> subscriptions, string planHandle)
    {
        return subscriptions.FirstOrDefault(s => !s.HasEnded
            && string.Equals(s.PlanHandle, planHandle, StringComparison.OrdinalIgnoreCase));
    }

    // Deterministic, so concurrent processes propose the same reference and only one can succeed.
    private static string NextReference(Subscriber subscriber, string planHandle,
        IReadOnlyList<CustomerSubscription> subscriptions)
    {
        var taken = subscriptions.Select(s => s.Reference).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var first = $"{subscriber.Reference}:{planHandle}";

        var candidate = first;
        for (var n = 2; taken.Contains(candidate); n++)
        {
            candidate = $"{first}:{n}";
        }

        return candidate;
    }
}

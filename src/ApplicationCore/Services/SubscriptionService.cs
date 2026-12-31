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
/// Subscription use cases. No billing data is stored locally: the subscriber's reference is the only link
/// to the billing system, so results survive application restarts.
///
/// Duplicate protection, in order:
/// 1. a per-subscriber lock, so a double-click is processed one request at a time;
/// 2. a read before every write, so an existing customer or live subscription is reused;
/// 3. deterministic references that the billing system refuses to accept twice, which covers
///    concurrent requests served by different application instances;
/// 4. a re-read after any failed write, because the write may have been applied anyway.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const int SettleAttempts = 5;
    private static readonly TimeSpan SettleDelay = TimeSpan.FromSeconds(1);

    private readonly ISubscriptionBillingGateway _billing;
    private readonly SubscriberLock _subscriberLock;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(ISubscriptionBillingGateway billing,
        SubscriberLock subscriberLock,
        IAppLogger<SubscriptionService> logger)
    {
        _billing = billing;
        _subscriberLock = subscriberLock;
        _logger = logger;
    }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default) =>
        _billing.ListPlansAsync(cancellationToken);

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber,
        string planHandle,
        CancellationToken cancellationToken = default)
    {
        var plan = await _billing.FindPlanAsync(planHandle, cancellationToken)
            ?? throw new SubscriptionPlanNotFoundException(planHandle);
        if (plan.RequiresPaymentMethod)
        {
            throw new PaymentMethodRequiredException(plan.Handle);
        }

        using var _ = await _subscriberLock.AcquireAsync(subscriber.Reference, cancellationToken);

        var customer = await EnsureCustomerAsync(subscriber, cancellationToken);
        var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken);

        var existing = FindLive(subscriptions, plan.Handle);
        if (existing is not null)
        {
            return new SubscribeResult(await SettleAsync(customer.Id, existing, cancellationToken), Created: false);
        }

        var reference = NextReference(customer.Id, plan.Handle, subscriptions);
        try
        {
            // Once a write starts it is not abandoned when the caller disconnects.
            var created = await _billing.CreateSubscriptionAsync(customer.Id, plan.Handle, reference, CancellationToken.None);
            _logger.LogInformation("Created subscription {0} to plan {1} for customer {2}.",
                created.Id, plan.Handle, customer.Id);
            return new SubscribeResult(created, Created: true);
        }
        catch (BillingException ex)
        {
            var applied = await TryReadAsync(async () =>
                FindLive(await _billing.ListSubscriptionsAsync(customer.Id, CancellationToken.None), plan.Handle));
            if (applied is null) throw;

            _logger.LogWarning("Subscribing customer {0} to plan {1} failed ({2}) but subscription {3} exists.",
                customer.Id, plan.Handle, ex.Message, applied.Id);
            return new SubscribeResult(await SettleAsync(customer.Id, applied, cancellationToken), Created: false);
        }
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(Subscriber subscriber,
        CancellationToken cancellationToken = default)
    {
        // Reading never creates a billing customer.
        var customer = await _billing.FindCustomerAsync(subscriber.Reference, cancellationToken);
        if (customer is null) return Array.Empty<CustomerSubscription>();

        var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id).ToList();
    }

    private async Task<BillingCustomer> EnsureCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        var customer = await _billing.FindCustomerAsync(subscriber.Reference, cancellationToken);
        if (customer is not null) return customer;

        try
        {
            return await _billing.CreateCustomerAsync(subscriber, CancellationToken.None);
        }
        catch (BillingException)
        {
            var applied = await TryReadAsync(() => _billing.FindCustomerAsync(subscriber.Reference, CancellationToken.None));
            if (applied is null) throw;
            return applied;
        }
    }

    /// <summary>
    /// A duplicate request can find a subscription another instance is still creating. Waits briefly so the
    /// caller is told its final state and next billing date; otherwise returns it as it is.
    /// </summary>
    private async Task<CustomerSubscription> SettleAsync(long customerId,
        CustomerSubscription subscription,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < SettleAttempts && subscription.IsSettling; attempt++)
        {
            await Task.Delay(SettleDelay, cancellationToken);
            var current = await TryReadAsync(async () =>
                (await _billing.ListSubscriptionsAsync(customerId, cancellationToken))
                    .FirstOrDefault(s => s.Id == subscription.Id));
            if (current is null) break;
            subscription = current;
        }
        return subscription;
    }

    /// <summary>Reads after a failed write; a failing read must not hide the original error.</summary>
    private async Task<T?> TryReadAsync<T>(Func<Task<T?>> read) where T : class
    {
        try
        {
            return await read();
        }
        catch (BillingException ex)
        {
            _logger.LogWarning("Could not confirm the outcome of a failed billing write: {0}", ex.Message);
            return null;
        }
    }

    private static CustomerSubscription? FindLive(IEnumerable<CustomerSubscription> subscriptions, string planHandle) =>
        subscriptions.FirstOrDefault(s => !s.IsEnded
            && string.Equals(s.PlanHandle, planHandle, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// "eshop:{customer}:{plan}:{n}". References are unique across the whole billing site, hence the customer id.
    /// An ended subscription keeps its reference, so n moves past every one already used. Concurrent requests
    /// see the same history and therefore produce the same value.
    /// </summary>
    private static string NextReference(long customerId,
        string planHandle,
        IEnumerable<CustomerSubscription> subscriptions)
    {
        var prefix = $"eshop:{customerId}:{planHandle}:";
        var lastUsed = subscriptions
            .Select(s => s.Reference)
            .Where(r => r is not null && r.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(r => int.TryParse(r!.AsSpan(prefix.Length), out var n) ? n : 0)
            .DefaultIfEmpty(0)
            .Max();

        return $"{prefix}{lastUsed + 1}";
    }
}

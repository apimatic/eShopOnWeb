using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// Subscribe flow. The billing system is the system of record, so nothing is persisted locally and
/// every decision is made from what the billing system reports.
/// </summary>
/// <remarks>
/// Duplicate protection has two layers:
/// <list type="number">
/// <item>A per-user lock, so concurrent requests to one instance run one after the other and the later
/// ones simply find the subscription.</item>
/// <item>Deterministic unique references on both the customer and the subscription, so that even requests
/// on different instances (or a retry after a lost response) cannot create a second record.</item>
/// </list>
/// </remarks>
public class SubscriptionService : ISubscriptionService
{
    private const string PendingState = "pending";
    private const int SettleAttempts = 4;
    private static readonly TimeSpan SettleDelay = TimeSpan.FromSeconds(1);

    private readonly ISubscriptionBillingGateway _billing;
    private readonly KeyedLock _locks;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(ISubscriptionBillingGateway billing, KeyedLock locks, IAppLogger<SubscriptionService> logger)
    {
        _billing = billing;
        _locks = locks;
        _logger = logger;
    }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default) =>
        _billing.ListPlansAsync(cancellationToken);

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(string customerReference,
        CancellationToken cancellationToken = default)
    {
        var customerId = await _billing.FindCustomerIdAsync(customerReference, cancellationToken);
        if (customerId is null) return Array.Empty<CustomerSubscription>();

        var subscriptions = await _billing.ListSubscriptionsAsync(customerId.Value, cancellationToken);
        return subscriptions.OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id).ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle,
        CancellationToken cancellationToken = default)
    {
        var plans = await _billing.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase))
            ?? throw new SubscriptionPlanNotFoundException(planHandle);

        using var _ = await _locks.AcquireAsync(subscriber.CustomerReference, cancellationToken);

        // From here on we write to the billing system. A caller that disconnects must not abort a write
        // half way, so the request's cancellation token is no longer used; the gateway has its own timeout.
        var customerId = await EnsureCustomerAsync(subscriber);

        var subscriptions = await _billing.ListSubscriptionsAsync(customerId);
        if (FindCurrent(subscriptions, plan.Handle) is { } current)
        {
            if (current.State == PendingState)
            {
                current = await ReadSettledAsync(customerId, plan.Handle) ?? current;
            }
            return new SubscribeResult(current, Created: false);
        }

        var reference = NextReference(subscriber.CustomerReference, plan.Handle, subscriptions);
        try
        {
            var created = await _billing.CreateSubscriptionAsync(customerId, plan.Handle, reference);
            _logger.LogInformation("Created subscription {0} to plan {1} for billing customer {2}.",
                created.Id, plan.Handle, customerId);
            return new SubscribeResult(created, Created: true);
        }
        catch (Exception ex) when (ex is BillingReferenceTakenException or BillingUnavailableException)
        {
            // Either another request won the race, or we lost the response and the signup may have
            // gone through anyway. Ask the billing system what actually happened.
            _logger.LogWarning("Subscription signup to plan {0} for billing customer {1} needs reconciliation: {2}",
                plan.Handle, customerId, ex.GetType().Name);

            if (await ReadSettledAsync(customerId, plan.Handle) is { } reconciled)
            {
                var createdByUs = ex is BillingUnavailableException && reconciled.Reference == reference;
                return new SubscribeResult(reconciled, createdByUs);
            }

            throw;
        }
    }

    /// <summary>
    /// Reads the plan's subscription back, allowing a signup still in flight a few moments to appear and to
    /// leave the transient "pending" state, so the caller gets a real state and billing date.
    /// </summary>
    private async Task<CustomerSubscription?> ReadSettledAsync(long customerId, string planHandle)
    {
        for (var attempt = 1; ; attempt++)
        {
            var found = FindCurrent(await _billing.ListSubscriptionsAsync(customerId), planHandle);
            if (attempt == SettleAttempts || found is { State: not PendingState }) return found;

            await Task.Delay(SettleDelay);
        }
    }

    private async Task<long> EnsureCustomerAsync(Subscriber subscriber)
    {
        if (await _billing.FindCustomerIdAsync(subscriber.CustomerReference) is { } existing) return existing;

        try
        {
            var id = await _billing.CreateCustomerAsync(subscriber);
            _logger.LogInformation("Created billing customer {0}.", id);
            return id;
        }
        catch (Exception ex) when (ex is BillingReferenceTakenException or BillingUnavailableException)
        {
            if (await _billing.FindCustomerIdAsync(subscriber.CustomerReference) is { } winner) return winner;
            throw;
        }
    }

    private static CustomerSubscription? FindCurrent(IEnumerable<CustomerSubscription> subscriptions, string planHandle) =>
        subscriptions
            .Where(s => !s.HasEnded && string.Equals(s.PlanHandle, planHandle, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(s => s.CreatedAt)
            .FirstOrDefault();

    /// <summary>
    /// Builds "{customer}:{plan}:{n}", where n is one past the highest already used. Concurrent requests
    /// see the same history and so produce the same reference; a signup after a cancellation gets a new one.
    /// </summary>
    private static string NextReference(string customerReference, string planHandle,
        IEnumerable<CustomerSubscription> subscriptions)
    {
        var prefix = $"{customerReference}:{planHandle}:";
        var highest = subscriptions
            .Select(s => s.Reference)
            .Where(r => r is not null && r.StartsWith(prefix, StringComparison.Ordinal))
            .Select(r => int.TryParse(r!.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0)
            .DefaultIfEmpty(0)
            .Max();

        return prefix + (highest + 1).ToString(CultureInfo.InvariantCulture);
    }
}

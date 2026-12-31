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
/// Recurring-subscription use cases. The billing system is the only store: the shopper is linked to
/// their billing customer by <see cref="Subscriber.Reference"/>, so nothing has to be persisted locally.
/// </summary>
/// <remarks>
/// Duplicate protection has two layers. A per-shopper lock serialises concurrent requests in this
/// process, and each attempt re-reads the billing system before writing. Across processes, both the
/// customer reference and the subscription reference are unique in the billing system, so the loser
/// of a race is rejected and then adopts the winner's record.
/// </remarks>
public class SubscriptionService : ISubscriptionService
{
    private readonly IBillingGateway _billing;
    private readonly ISubscriberDirectory _subscribers;
    private readonly KeyedAsyncLock _locks;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(IBillingGateway billing,
        ISubscriberDirectory subscribers,
        KeyedAsyncLock locks,
        IAppLogger<SubscriptionService> logger)
    {
        _billing = billing;
        _subscribers = subscribers;
        _locks = locks;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var plans = await _billing.ListPlansAsync(cancellationToken);
        return plans.OrderBy(p => p.PriceInCents).ThenBy(p => p.Name, StringComparer.Ordinal).ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(string userName, string planHandle,
        CancellationToken cancellationToken = default)
    {
        var subscriber = await GetSubscriberAsync(userName);

        // Only plans in the configured catalog may be subscribed to.
        var plans = await _billing.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase))
            ?? throw new PlanNotFoundException(planHandle);

        if (plan.RequiresPaymentMethod)
        {
            throw new BillingRejectedException(
                $"Plan '{plan.Handle}' requires a payment method, which is not supported yet.");
        }

        using var _ = await _locks.AcquireAsync(subscriber.Reference, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        // From here on the caller's token is deliberately not used. Abandoning a write half way (a client
        // that disconnects, a browser that cancels the first of two clicks) would release the lock while
        // the billing system may still be creating the record. The gateway's own timeout bounds the work.
        var customer = await EnsureCustomerAsync(subscriber);

        var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, CancellationToken.None);
        var existing = FindLive(subscriptions, plan.Handle);
        if (existing is not null)
        {
            return new SubscribeResult(existing, Created: false);
        }

        try
        {
            var created = await _billing.CreateSubscriptionAsync(customer.Id, plan.Handle,
                NextReference(customer.Id, plan.Handle, subscriptions), CancellationToken.None);

            _logger.LogInformation("Created subscription {SubscriptionId} to plan {PlanHandle}", created.Id, plan.Handle);
            return new SubscribeResult(created, Created: true);
        }
        catch (BillingException ex) when (ex is BillingRejectedException or BillingUnavailableException)
        {
            // Either another process won the race, or the write succeeded and only the answer was lost.
            var found = await TryAsync(async () => FindLive(
                await _billing.ListSubscriptionsAsync(customer.Id, CancellationToken.None), plan.Handle));
            if (found is null) throw;

            _logger.LogWarning("Recovered subscription {SubscriptionId} after a failed create call", found.Id);
            return new SubscribeResult(found, Created: false);
        }
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(string userName,
        CancellationToken cancellationToken = default)
    {
        var subscriber = await GetSubscriberAsync(userName);

        // Reading never creates a customer.
        var customer = await _billing.FindCustomerAsync(subscriber.Reference, cancellationToken);
        if (customer is null) return Array.Empty<CustomerSubscription>();

        var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id).ToList();
    }

    private async Task<Subscriber> GetSubscriberAsync(string userName) =>
        await _subscribers.FindByUserNameAsync(userName) ?? throw new SubscriberNotFoundException();

    private async Task<BillingCustomer> EnsureCustomerAsync(Subscriber subscriber)
    {
        var customer = await _billing.FindCustomerAsync(subscriber.Reference, CancellationToken.None);
        if (customer is not null) return customer;

        try
        {
            return await _billing.CreateCustomerAsync(subscriber, CancellationToken.None);
        }
        catch (BillingException ex) when (ex is BillingRejectedException or BillingUnavailableException)
        {
            var found = await TryAsync(() => _billing.FindCustomerAsync(subscriber.Reference, CancellationToken.None));
            if (found is null) throw;

            return found;
        }
    }

    /// <summary>Returns null if the recovery read itself fails, so the original error is reported.</summary>
    private static async Task<T?> TryAsync<T>(Func<Task<T?>> read) where T : class
    {
        try
        {
            return await read();
        }
        catch (BillingException)
        {
            return null;
        }
    }

    private static CustomerSubscription? FindLive(IEnumerable<CustomerSubscription> subscriptions, string planHandle) =>
        subscriptions.FirstOrDefault(s => s.IsLive && string.Equals(s.PlanHandle, planHandle, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Deterministic for a given billing state, so racing processes collide on it. The sequence number
    /// lets a shopper subscribe again after cancelling, because references are never reusable.
    /// </summary>
    private static string NextReference(int customerId, string planHandle, IEnumerable<CustomerSubscription> subscriptions)
    {
        var prefix = string.Create(CultureInfo.InvariantCulture, $"eshop:{customerId}:{planHandle}:");
        var last = subscriptions
            .Where(s => s.Reference?.StartsWith(prefix, StringComparison.Ordinal) == true)
            .Select(s => int.TryParse(s.Reference![prefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0)
            .DefaultIfEmpty(0)
            .Max();

        return prefix + (last + 1).ToString(CultureInfo.InvariantCulture);
    }
}

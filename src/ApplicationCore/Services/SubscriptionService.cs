using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// Idempotency rests on deterministic references that the billing system keeps unique, so it holds
/// across restarts and app instances without a local copy of billing data. The in-process lock only
/// spares the common double-click a rejected round trip.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const int MAX_PENDING_CHECKS = 10;
    private static readonly TimeSpan _pendingCheckInterval = TimeSpan.FromMilliseconds(500);

    private static readonly SemaphoreSlim[] _subscribeLocks =
        Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private readonly IBillingGateway _billingGateway;

    public SubscriptionService(IBillingGateway billingGateway)
    {
        _billingGateway = billingGateway;
    }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default) =>
        _billingGateway.ListPlansAsync(cancellationToken);

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(Subscriber subscriber,
        CancellationToken cancellationToken = default)
    {
        var customer = await _billingGateway.FindCustomerAsync(GetCustomerReference(subscriber), cancellationToken);
        if (customer is null)
        {
            return Array.Empty<CustomerSubscription>();
        }

        var subscriptions = await _billingGateway.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.OrderByDescending(s => s.CreatedAt).ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle,
        CancellationToken cancellationToken = default)
    {
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));

        var plans = await _billingGateway.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => p.Handle == planHandle)
            ?? throw new SubscriptionPlanNotFoundException(planHandle);
        if (plan.RequiresPaymentMethod)
        {
            throw new PaymentMethodRequiredException(plan.Handle);
        }

        var customerReference = GetCustomerReference(subscriber);
        var subscribeLock = _subscribeLocks[(uint)customerReference.GetHashCode() % _subscribeLocks.Length];
        await subscribeLock.WaitAsync(cancellationToken);
        try
        {
            var customer = await EnsureCustomerAsync(subscriber, customerReference, cancellationToken);
            return await EnsureSubscriptionAsync(customer, plan.Handle, cancellationToken);
        }
        finally
        {
            subscribeLock.Release();
        }
    }

    /// <summary>
    /// Keyed on the user name because that is how the rest of the store identifies a buyer (baskets, orders).
    /// Hashed so that no personal data ends up in request URLs and any user name fits.
    /// </summary>
    public static string GetCustomerReference(Subscriber subscriber)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(subscriber.UserName.ToUpperInvariant()));
        return $"eshoponweb-{Convert.ToHexString(hash, 0, 16).ToLowerInvariant()}";
    }

    private async Task<BillingCustomer> EnsureCustomerAsync(Subscriber subscriber, string reference,
        CancellationToken cancellationToken)
    {
        var existing = await _billingGateway.FindCustomerAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        // The store does not collect names, but the billing system requires both.
        var newCustomer = new NewBillingCustomer(reference, subscriber.Email.Split('@')[0], "Shopper", subscriber.Email);
        try
        {
            return await _billingGateway.CreateCustomerAsync(newCustomer, cancellationToken);
        }
        catch (Exception ex) when (ex is BillingRejectedException or BillingUnavailableException)
        {
            // Either another request won the race for this reference, or our own write went through unconfirmed.
            var customer = await TryFindAsync(() => _billingGateway.FindCustomerAsync(reference, cancellationToken));
            if (customer is null)
            {
                throw;
            }
            return customer;
        }
    }

    private async Task<SubscribeResult> EnsureSubscriptionAsync(BillingCustomer customer, string planHandle,
        CancellationToken cancellationToken)
    {
        var subscriptions = await _billingGateway.ListSubscriptionsAsync(customer.Id, cancellationToken);
        var current = await WaitUntilSettledAsync(subscriptions.FirstOrDefault(s => IsCurrent(s, planHandle)), cancellationToken);
        if (current is not null && !current.HasEnded)
        {
            return new SubscribeResult(current, Created: false);
        }

        var reference = GetNextSubscriptionReference(customer.Reference, planHandle, subscriptions);
        try
        {
            var created = await _billingGateway.CreateSubscriptionAsync(customer.Id, planHandle, reference, cancellationToken);
            return new SubscribeResult(created, Created: true);
        }
        catch (Exception ex) when (ex is BillingRejectedException or BillingUnavailableException)
        {
            // Same two cases as for the customer above.
            var subscription = await WaitUntilSettledAsync(
                await TryFindAsync(() => _billingGateway.FindSubscriptionAsync(reference, cancellationToken)), cancellationToken);
            if (subscription is null || !IsCurrent(subscription, planHandle))
            {
                throw;
            }
            return new SubscribeResult(subscription, Created: ex is BillingUnavailableException);
        }
    }

    /// <summary>
    /// A subscription another request is still creating has no billing date yet and may still fail, so give it
    /// a moment. Returns null if it disappears, and the last known version if it takes too long.
    /// </summary>
    private async Task<CustomerSubscription?> WaitUntilSettledAsync(CustomerSubscription? subscription,
        CancellationToken cancellationToken)
    {
        for (var check = 0; check < MAX_PENDING_CHECKS && subscription is { State: SubscriptionStates.Pending, Reference: not null }; check++)
        {
            await Task.Delay(_pendingCheckInterval, cancellationToken);
            subscription = await _billingGateway.FindSubscriptionAsync(subscription.Reference, cancellationToken);
        }
        return subscription;
    }

    private static bool IsCurrent(CustomerSubscription subscription, string planHandle) =>
        subscription.PlanHandle == planHandle && !subscription.HasEnded;

    /// <summary>
    /// Ended subscriptions keep their reference, so signing up again needs a new one. Concurrent requests see
    /// the same history and therefore compete for the same reference, which only one of them can get.
    /// </summary>
    private static string GetNextSubscriptionReference(string customerReference, string planHandle,
        IReadOnlyList<CustomerSubscription> subscriptions)
    {
        var used = subscriptions.Select(s => s.Reference).ToHashSet();
        var sequence = 1;
        while (used.Contains(Format(sequence)))
        {
            sequence++;
        }
        return Format(sequence);

        string Format(int number) => $"{customerReference}:{planHandle}:{number}";
    }

    /// <summary>
    /// A failed check must not hide the original failure, so it counts as "not found".
    /// </summary>
    private static async Task<T?> TryFindAsync<T>(Func<Task<T?>> find) where T : class
    {
        try
        {
            return await find();
        }
        catch (BillingException)
        {
            return null;
        }
    }
}

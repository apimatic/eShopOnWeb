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
/// Subscription use cases. The billing system is the only store: nothing is mapped locally, so
/// the result survives restarts and database re-seeding.
/// </summary>
/// <remarks>
/// A shopper never gets two customers or two running subscriptions to the same plan:
/// <list type="bullet">
/// <item>requests for one shopper are serialized within this process, and existing records are reused;</item>
/// <item>across processes, the billing system enforces unique customer and subscription references,
/// and concurrent requests compute the same references.</item>
/// </list>
/// </remarks>
public class SubscriptionService : ISubscriptionService
{
    // Striped rather than per-shopper so that memory stays bounded.
    private static readonly SemaphoreSlim[] _locks =
        Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private readonly IBillingGateway _billing;

    public SubscriptionService(IBillingGateway billing)
    {
        _billing = billing;
    }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
        => _billing.ListPlansAsync(cancellationToken);

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
    {
        var customerId = await _billing.FindCustomerIdAsync(subscriber.Reference, cancellationToken);
        if (customerId is null)
        {
            return Array.Empty<CustomerSubscription>();
        }

        var subscriptions = await _billing.ListSubscriptionsAsync(customerId.Value, cancellationToken);
        return subscriptions.OrderByDescending(s => s.CreatedAt).ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken cancellationToken = default)
    {
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));

        // Only plans from the configured catalog may be subscribed to.
        var plans = await _billing.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase))
            ?? throw new BillingException(BillingError.PlanNotFound, $"There is no subscription plan '{planHandle}'.");

        var subscriberLock = _locks[(uint)subscriber.Reference.GetHashCode() % _locks.Length];
        await subscriberLock.WaitAsync(cancellationToken);
        try
        {
            var customerId = await EnsureCustomerAsync(subscriber, cancellationToken);
            var subscriptions = await _billing.ListSubscriptionsAsync(customerId, cancellationToken);

            var existing = FindCurrent(subscriptions, plan.Handle);
            if (existing is not null)
            {
                return new SubscribeResult(existing, Created: false);
            }

            if (plan.RequiresPaymentMethod)
            {
                throw new BillingException(BillingError.PaymentMethodRequired,
                    $"Plan '{plan.Handle}' requires a payment method, which this store cannot collect yet.");
            }

            return await CreateSubscriptionAsync(customerId, plan.Handle, NextReference(customerId, plan.Handle, subscriptions));
        }
        finally
        {
            subscriberLock.Release();
        }
    }

    private async Task<long> EnsureCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        var customerId = await _billing.FindCustomerIdAsync(subscriber.Reference, cancellationToken);
        if (customerId is not null)
        {
            return customerId.Value;
        }

        try
        {
            // Not cancellable: an abandoned write leaves its outcome unknown.
            return await _billing.CreateCustomerAsync(subscriber, CancellationToken.None);
        }
        catch (BillingException ex) when (ex.Error is BillingError.Rejected or BillingError.Unavailable)
        {
            // Another request may have created it first, or ours succeeded and the response was lost.
            customerId = await _billing.FindCustomerIdAsync(subscriber.Reference, CancellationToken.None);
            if (customerId is null)
            {
                throw;
            }

            return customerId.Value;
        }
    }

    private async Task<SubscribeResult> CreateSubscriptionAsync(long customerId, string planHandle, string reference)
    {
        try
        {
            var created = await _billing.CreateSubscriptionAsync(customerId, planHandle, reference, CancellationToken.None);
            return new SubscribeResult(created, Created: true);
        }
        catch (BillingException ex) when (ex.Error is BillingError.Rejected or BillingError.Unavailable)
        {
            // Never retry the write blindly. Read back to see whether the subscription exists.
            var subscriptions = await _billing.ListSubscriptionsAsync(customerId, CancellationToken.None);

            var ours = subscriptions.FirstOrDefault(s => s.Reference == reference && !s.HasEnded);
            if (ours is not null)
            {
                // A rejection means someone else used the reference first; otherwise we created it.
                return new SubscribeResult(ours, Created: ex.Error == BillingError.Unavailable);
            }

            var other = FindCurrent(subscriptions, planHandle);
            if (other is not null)
            {
                return new SubscribeResult(other, Created: false);
            }

            throw;
        }
    }

    private static CustomerSubscription? FindCurrent(IEnumerable<CustomerSubscription> subscriptions, string planHandle)
        => subscriptions.FirstOrDefault(s => !s.HasEnded &&
            string.Equals(s.PlanHandle, planHandle, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Subscription references stay reserved after cancellation, so each new subscription to a plan
    /// takes the next sequence number.
    /// </summary>
    private static string NextReference(long customerId, string planHandle, IEnumerable<CustomerSubscription> subscriptions)
    {
        var prefix = $"eshop-{customerId}-{planHandle}-";
        var lastUsed = subscriptions
            .Where(s => s.Reference?.StartsWith(prefix, StringComparison.Ordinal) == true)
            .Select(s => int.TryParse(s.Reference!.Substring(prefix.Length), out var sequence) ? sequence : 0)
            .DefaultIfEmpty(0)
            .Max();

        return prefix + (lastUsed + 1);
    }
}

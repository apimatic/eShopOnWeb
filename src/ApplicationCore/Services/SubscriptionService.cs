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
/// Subscription signup on top of the billing system of record. Nothing is stored locally: the billing
/// customer is found by <see cref="Shopper.Reference"/> every time.
/// </summary>
/// <remarks>
/// Duplicate signups are prevented in three layers: requests for one shopper are serialized within the
/// process; an existing live subscription to the plan is returned instead of creating another; and every
/// subscription is created with a predictable reference, which the billing system refuses to accept twice.
/// The last layer is what covers several application instances.
/// </remarks>
public class SubscriptionService : ISubscriptionService
{
    private const int MaxReferenceAttempts = 3;

    private readonly IBillingGateway _billing;
    private readonly KeyedAsyncLock _shopperLocks;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(IBillingGateway billing, KeyedAsyncLock shopperLocks,
        IAppLogger<SubscriptionService> logger)
    {
        _billing = billing;
        _shopperLocks = shopperLocks;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var plans = await _billing.ListPlansAsync(cancellationToken);
        return plans.OrderBy(p => p.PriceInCents).ThenBy(p => p.Handle, StringComparer.Ordinal).ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(Shopper shopper, string planHandle,
        CancellationToken cancellationToken = default)
    {
        Guard.Against.Null(shopper, nameof(shopper));
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));

        // Only plans of the configured product family may be subscribed to.
        var plans = await _billing.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new PlanNotFoundException(planHandle);

        using var shopperLock = await _shopperLocks.AcquireAsync(shopper.Reference, cancellationToken);

        var customer = await EnsureCustomerAsync(shopper, cancellationToken);
        var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken);

        var existing = subscriptions
            .Where(s => !s.IsEnded && s.IsForPlan(plan.Handle))
            .OrderByDescending(s => s.CreatedAt)
            .FirstOrDefault();
        if (existing is not null)
        {
            return new SubscribeResult(existing, Created: false);
        }

        return await CreateSubscriptionAsync(customer, plan, subscriptions, cancellationToken);
    }

    public async Task<IReadOnlyList<ShopperSubscription>> ListSubscriptionsAsync(Shopper shopper,
        CancellationToken cancellationToken = default)
    {
        Guard.Against.Null(shopper, nameof(shopper));

        var customer = await _billing.FindCustomerAsync(shopper.Reference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<ShopperSubscription>();
        }

        var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.OrderByDescending(s => s.CreatedAt).ToList();
    }

    private async Task<BillingCustomer> EnsureCustomerAsync(Shopper shopper, CancellationToken cancellationToken)
    {
        var customer = await _billing.FindCustomerAsync(shopper.Reference, cancellationToken);
        if (customer is not null)
        {
            return customer;
        }

        try
        {
            customer = await _billing.CreateCustomerAsync(shopper, cancellationToken);
            _logger.LogInformation("Created billing customer {CustomerId}", customer.Id);
            return customer;
        }
        catch (BillingException ex) when (ex.Failure == BillingFailure.Rejected)
        {
            // References are unique, so another instance may have created the customer in the meantime.
            customer = await _billing.FindCustomerAsync(shopper.Reference, cancellationToken);
            if (customer is null)
            {
                throw;
            }
            return customer;
        }
    }

    private async Task<SubscribeResult> CreateSubscriptionAsync(BillingCustomer customer, SubscriptionPlan plan,
        IReadOnlyList<ShopperSubscription> subscriptions, CancellationToken cancellationToken)
    {
        // The sequence number moves on after a subscription ends, so the shopper can sign up again.
        var prefix = $"{customer.Reference}:{plan.Handle}:";
        var sequence = subscriptions.Count(s => s.Reference?.StartsWith(prefix, StringComparison.Ordinal) == true);

        for (var attempt = 1; ; attempt++, sequence++)
        {
            var reference = prefix + sequence;
            try
            {
                var created = await _billing.CreateSubscriptionAsync(
                    new NewSubscription(customer.Id, plan.Handle, reference), cancellationToken);
                _logger.LogInformation("Created subscription {SubscriptionId} on plan {PlanHandle} for customer {CustomerId}",
                    created.Id, plan.Handle, customer.Id);
                return new SubscribeResult(created, Created: true);
            }
            catch (BillingException ex) when (ex.Failure == BillingFailure.Rejected)
            {
                // Find out whether the rejection was because the reference is already in use.
                var holder = await _billing.FindSubscriptionAsync(reference, cancellationToken);
                if (holder is null || attempt == MaxReferenceAttempts)
                {
                    throw;
                }

                if (!holder.IsEnded && holder.CustomerId == customer.Id && holder.IsForPlan(plan.Handle))
                {
                    _logger.LogWarning("Subscription {SubscriptionId} was created concurrently; returning it", holder.Id);
                    return new SubscribeResult(holder, Created: false);
                }
            }
        }
    }
}

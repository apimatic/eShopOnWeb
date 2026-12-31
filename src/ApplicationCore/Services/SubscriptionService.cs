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
/// Recurring subscriptions. The billing system is the system of record: nothing is stored locally,
/// the shopper is linked to the billing customer through <see cref="Subscriber.Reference"/>.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const int MaxReferenceAttempts = 5;

    private readonly IBillingGateway _billing;
    private readonly SubscriberLock _subscriberLock;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(IBillingGateway billing, SubscriberLock subscriberLock, IAppLogger<SubscriptionService> logger)
    {
        _billing = billing;
        _subscriberLock = subscriberLock;
        _logger = logger;
    }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default) =>
        _billing.ListPlansAsync(cancellationToken);

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
    {
        // Reading never creates a customer.
        var customer = await _billing.FindCustomerAsync(subscriber.Reference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<CustomerSubscription>();
        }

        var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.OrderByDescending(s => s.CreatedAt).ToList();
    }

    /// <summary>
    /// Subscribes the shopper to a plan. Idempotent per shopper and plan: while a subscription to the plan
    /// has not ended, it is returned instead of creating another one.
    /// </summary>
    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken cancellationToken = default)
    {
        var plans = await _billing.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase))
            ?? throw new SubscriptionPlanNotFoundException(planHandle);
        if (plan.RequiresPaymentMethod)
        {
            throw new PaymentMethodRequiredException(plan.Handle);
        }

        using var subscriberLock = await _subscriberLock.AcquireAsync(subscriber.Reference, cancellationToken);

        var customer = await EnsureCustomerAsync(subscriber, cancellationToken);

        var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken);
        var onPlan = subscriptions.Where(s => IsOnPlan(s, plan)).ToList();
        var current = onPlan.FirstOrDefault(s => !s.IsEnded);
        if (current is not null)
        {
            return new SubscribeResult(current, Created: false);
        }

        // The reference is derived from what already exists, so that concurrent requests (also from
        // other instances of this API) pick the same one and only one of them can succeed.
        for (var sequence = onPlan.Count; sequence < onPlan.Count + MaxReferenceAttempts; sequence++)
        {
            var reference = $"{subscriber.Reference}:{plan.Handle}:{sequence}";
            try
            {
                // Writes are not cancelled with the request: an abandoned write has an unknown outcome.
                var created = await _billing.CreateSubscriptionAsync(
                    new NewSubscription(customer.Id, plan.Handle, reference), CancellationToken.None);
                _logger.LogInformation("Created subscription {SubscriptionId} to plan {Plan}.", created.Id, plan.Handle);
                return new SubscribeResult(created, Created: true);
            }
            catch (BillingException ex) when (ex is BillingRejectedException or BillingUnavailableException)
            {
                var holder = await _billing.FindSubscriptionAsync(reference, CancellationToken.None);
                if (holder is null)
                {
                    throw;
                }

                if (holder.CustomerId == customer.Id && !holder.IsEnded && IsOnPlan(holder, plan))
                {
                    // Either our write succeeded but the response was lost, or another request got there first.
                    _logger.LogWarning("Recovered subscription {SubscriptionId} after a failed create.", holder.Id);
                    return new SubscribeResult(holder, Created: ex is BillingUnavailableException);
                }

                // The reference belongs to an older subscription; try the next one.
            }
        }

        throw new BillingRejectedException(new[] { "No free subscription reference for this plan." });
    }

    private async Task<BillingCustomer> EnsureCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        var customer = await _billing.FindCustomerAsync(subscriber.Reference, cancellationToken);
        if (customer is not null)
        {
            return customer;
        }

        try
        {
            return await _billing.CreateCustomerAsync(subscriber, CancellationToken.None);
        }
        catch (BillingException ex) when (ex is BillingRejectedException or BillingUnavailableException)
        {
            // References are unique in billing: if the customer exists now, use it.
            customer = await _billing.FindCustomerAsync(subscriber.Reference, CancellationToken.None);
            if (customer is null)
            {
                throw;
            }

            return customer;
        }
    }

    private static bool IsOnPlan(CustomerSubscription subscription, SubscriptionPlan plan) =>
        string.Equals(subscription.PlanHandle, plan.Handle, StringComparison.OrdinalIgnoreCase);
}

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
/// Subscribes shoppers to plans. The billing system is the only store: a shopper is linked to their
/// customer and subscriptions through references derived from the user name, which the billing system
/// keeps unique. That makes repeated or concurrent requests safe, also across restarts and instances.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const string ReferencePrefix = "eshoponweb";
    private const int MaxReferenceAttempts = 5;

    private readonly IBillingGateway _billingGateway;
    private readonly KeyedLock _subscriberLock;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(IBillingGateway billingGateway, KeyedLock subscriberLock, IAppLogger<SubscriptionService> logger)
    {
        _billingGateway = billingGateway;
        _subscriberLock = subscriberLock;
        _logger = logger;
    }

    // The user name, not the identity user id: ids are regenerated when the database is re-seeded.
    public static string CustomerReferenceFor(Subscriber subscriber) =>
        $"{ReferencePrefix}:{subscriber.UserName.Trim().ToLowerInvariant()}";

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var plans = await _billingGateway.ListPlansAsync(cancellationToken);
        return plans.OrderBy(p => p.PriceInCents).ThenBy(p => p.Handle, StringComparer.Ordinal).ToList();
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
    {
        var customer = await _billingGateway.FindCustomerByReferenceAsync(CustomerReferenceFor(subscriber), cancellationToken);
        if (customer is null) return Array.Empty<CustomerSubscription>();

        var subscriptions = await _billingGateway.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id).ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string? planHandle, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new BillingException(BillingError.InvalidRequest, "planHandle is required.");
        }

        // Only plans of the configured catalog can be subscribed to.
        var plans = await _billingGateway.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new BillingException(BillingError.PlanNotFound, $"No subscription plan with handle '{planHandle.Trim()}' exists.");

        if (plan.RequiresPaymentMethod)
        {
            throw new BillingException(BillingError.PaymentMethodRequired,
                $"Plan '{plan.Handle}' requires a payment method, which cannot be collected here.");
        }

        var customerReference = CustomerReferenceFor(subscriber);
        using var _ = await _subscriberLock.AcquireAsync(customerReference, cancellationToken);

        var customer = await EnsureCustomerAsync(subscriber, customerReference, cancellationToken);
        var subscriptions = await _billingGateway.ListSubscriptionsAsync(customer.Id, cancellationToken);
        var forPlan = subscriptions.Where(s => s.IsForPlan(plan.Handle)).ToList();

        var current = forPlan.FirstOrDefault(s => !s.IsEnded);
        if (current is not null) return new SubscribeResult(current, Created: false);

        return await CreateSubscriptionAsync(customer, plan, forPlan.Count + 1);
    }

    private async Task<BillingCustomer> EnsureCustomerAsync(Subscriber subscriber, string reference, CancellationToken cancellationToken)
    {
        var customer = await _billingGateway.FindCustomerByReferenceAsync(reference, cancellationToken);
        if (customer is not null) return customer;

        var firstName = subscriber.Email.Split('@')[0];
        var newCustomer = new NewBillingCustomer(reference,
            string.IsNullOrWhiteSpace(firstName) ? subscriber.UserName : firstName, "Shopper", subscriber.Email);

        try
        {
            // Writes are not tied to the request: abandoning one half-way leaves its outcome unknown.
            return await _billingGateway.CreateCustomerAsync(newCustomer, CancellationToken.None);
        }
        catch (BillingException ex) when (ex.Error is BillingError.Rejected or BillingError.Unavailable)
        {
            // Another instance may have created it, or our write succeeded and only the response was lost.
            customer = await _billingGateway.FindCustomerByReferenceAsync(reference, CancellationToken.None);
            if (customer is null) throw;
            return customer;
        }
    }

    private async Task<SubscribeResult> CreateSubscriptionAsync(BillingCustomer customer, SubscriptionPlan plan, int ordinal)
    {
        // Concurrent requests compute the same ordinal, so the billing system lets only one of them through.
        for (var attempt = 0; attempt < MaxReferenceAttempts; attempt++, ordinal++)
        {
            var reference = $"{customer.Reference}:{plan.Handle}:{ordinal}";
            try
            {
                var created = await _billingGateway.CreateSubscriptionAsync(
                    new NewBillingSubscription(customer.Id, plan.Handle, reference), CancellationToken.None);
                _logger.LogInformation("Created subscription {0} to plan {1} for billing customer {2}.",
                    created.Id, plan.Handle, customer.Id);
                return new SubscribeResult(created, Created: true);
            }
            catch (BillingException ex) when (ex.Error is BillingError.Rejected or BillingError.Unavailable)
            {
                var existing = await _billingGateway.FindSubscriptionByReferenceAsync(reference, CancellationToken.None);
                if (existing is null) throw;

                if (existing.CustomerId == customer.Id && existing.IsForPlan(plan.Handle) && !existing.IsEnded)
                {
                    // After an unanswered write the subscription found is the one this request made.
                    return new SubscribeResult(existing, Created: ex.Error == BillingError.Unavailable);
                }

                _logger.LogWarning("Subscription reference for billing customer {0} is already used by subscription {1}.",
                    customer.Id, existing.Id);
            }
        }

        throw new BillingException(BillingError.Rejected, "A new subscription reference could not be allocated.");
    }
}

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
/// Subscription use cases. The billing system is the only store of customers and subscriptions;
/// shoppers are linked to it by a customer reference derived from their user name.
///
/// A shopper holds at most one live subscription per plan. Repeated or concurrent requests are
/// made safe by three things: a per-shopper lock in this process, the billing system's unique
/// customer reference, and a deterministic unique subscription reference that stops a second
/// application instance from creating the same enrollment.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private readonly IBillingGateway _billing;
    private readonly SubscriberLock _subscriberLock;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(IBillingGateway billing,
        SubscriberLock subscriberLock,
        IAppLogger<SubscriptionService> logger)
    {
        _billing = billing;
        _subscriberLock = subscriberLock;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var plans = await _billing.ListPlansAsync(cancellationToken);
        return plans.OrderBy(p => p.PriceInCents).ThenBy(p => p.Name, StringComparer.Ordinal).ToList();
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(Subscriber subscriber,
        CancellationToken cancellationToken = default)
    {
        var customer = await _billing.FindCustomerByReferenceAsync(CustomerReference(subscriber), cancellationToken);
        if (customer is null)
        {
            return Array.Empty<CustomerSubscription>();
        }

        var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id).ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle,
        CancellationToken cancellationToken = default)
    {
        var plans = await _billing.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase))
            ?? throw new SubscriptionPlanNotFoundException(planHandle);

        var customerReference = CustomerReference(subscriber);
        using var _ = await _subscriberLock.AcquireAsync(customerReference, cancellationToken);

        var customer = await EnsureCustomerAsync(subscriber, customerReference, cancellationToken);
        var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken);

        var existing = FindLive(subscriptions, plan);
        if (existing is not null)
        {
            return new SubscribeResult(existing, Created: false);
        }

        var newSubscription = new NewSubscription(customer.Id, plan,
            NextSubscriptionReference(customer.Id, plan, subscriptions));
        try
        {
            // Not cancellable: abandoning a write halfway would release the lock while the
            // billing system may still be creating the subscription.
            var created = await _billing.CreateSubscriptionAsync(newSubscription, CancellationToken.None);
            _logger.LogInformation("Created subscription {SubscriptionId} to plan {PlanHandle} for customer {CustomerId}.",
                created.Id, plan.Handle, customer.Id);
            return new SubscribeResult(created, Created: true);
        }
        catch (BillingException ex) when (ex is BillingRejectedException or BillingUnavailableException)
        {
            // Another instance may have won the race, or the response to a successful write was lost.
            subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, CancellationToken.None);
            existing = FindLive(subscriptions, plan);
            if (existing is null)
            {
                throw;
            }

            _logger.LogWarning("Subscription create for customer {CustomerId} failed, but subscription {SubscriptionId} exists.",
                customer.Id, existing.Id);
            return new SubscribeResult(existing, Created: false);
        }
    }

    private async Task<BillingCustomer> EnsureCustomerAsync(Subscriber subscriber, string reference,
        CancellationToken cancellationToken)
    {
        var customer = await _billing.FindCustomerByReferenceAsync(reference, cancellationToken);
        if (customer is not null)
        {
            return customer;
        }

        var email = string.IsNullOrWhiteSpace(subscriber.Email) ? subscriber.UserName : subscriber.Email;
        var localPart = email.Split('@')[0];
        var newCustomer = new NewBillingCustomer(reference,
            FirstName: localPart.Length > 0 ? localPart : email,
            // eShopOnWeb accounts carry no personal name, and the billing system requires one.
            LastName: "eShopOnWeb",
            Email: email);
        try
        {
            return await _billing.CreateCustomerAsync(newCustomer, CancellationToken.None);
        }
        catch (BillingException ex) when (ex is BillingRejectedException or BillingUnavailableException)
        {
            // The reference is unique in the billing system, so a lost race shows up here.
            customer = await _billing.FindCustomerByReferenceAsync(reference, CancellationToken.None);
            if (customer is null)
            {
                throw;
            }

            return customer;
        }
    }

    /// <summary>
    /// User names are case-insensitive in ASP.NET Core Identity, and are stable across restarts
    /// (unlike user ids in the in-memory database). eShopOnWeb also keys baskets and orders on them.
    /// </summary>
    public static string CustomerReference(Subscriber subscriber) => subscriber.UserName.Trim().ToLowerInvariant();

    private static CustomerSubscription? FindLive(IEnumerable<CustomerSubscription> subscriptions, SubscriptionPlan plan) =>
        subscriptions.FirstOrDefault(s => !s.HasEnded
            && string.Equals(s.PlanHandle, plan.Handle, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Concurrent requests see the same history and so compute the same reference; after a
    /// subscription ends, the sequence number moves on.
    /// </summary>
    private static string NextSubscriptionReference(int customerId, SubscriptionPlan plan,
        IEnumerable<CustomerSubscription> subscriptions)
    {
        var prefix = string.Create(CultureInfo.InvariantCulture, $"eshop:{customerId}:{plan.Handle}:");
        var last = subscriptions
            .Select(s => s.Reference is not null && s.Reference.StartsWith(prefix, StringComparison.Ordinal)
                && int.TryParse(s.Reference.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var n)
                    ? n
                    : 0)
            .DefaultIfEmpty(0)
            .Max();

        return prefix + (last + 1).ToString(CultureInfo.InvariantCulture);
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

/// <summary>
/// In-memory billing system that enforces unique references, as Maxio does.
/// Also compiled into PublicApiIntegrationTests.
/// </summary>
public class FakeBillingGateway : IBillingGateway
{
    public static readonly SubscriptionPlan Pro = new(1, "pro", "Pro", null, 29900, 1, "month", false);
    public static readonly SubscriptionPlan Basic = new(2, "basic", "Basic", null, 2900, 1, "month", false);

    private readonly object _gate = new();
    private int _nextId = 100;

    public List<(int CustomerId, CustomerSubscription Subscription)> Subscriptions { get; } = new();
    public List<BillingCustomer> Customers { get; } = new();

    /// <summary>Runs before a create is applied; used to stage races and failures.</summary>
    public Action? BeforeCreateCustomer { get; set; }
    public Action? BeforeCreateSubscription { get; set; }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<SubscriptionPlan>>(new[] { Pro, Basic });

    public async Task<BillingCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        lock (_gate)
        {
            return Customers.SingleOrDefault(c => c.Reference == reference);
        }
    }

    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        BeforeCreateCustomer?.Invoke();
        return AddCustomer(customer.Reference);
    }

    public BillingCustomer AddCustomer(string reference)
    {
        lock (_gate)
        {
            if (Customers.Any(c => c.Reference == reference))
            {
                throw new BillingRejectedException(new[] { "Reference: must be unique - that value has been taken." });
            }

            var created = new BillingCustomer(_nextId++, reference);
            Customers.Add(created);
            return created;
        }
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(int customerId, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        lock (_gate)
        {
            return Subscriptions.Where(s => s.CustomerId == customerId).Select(s => s.Subscription).ToList();
        }
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(NewSubscription subscription, CancellationToken cancellationToken = default)
    {
        await Task.Delay(5, cancellationToken);
        BeforeCreateSubscription?.Invoke();
        return AddSubscription(subscription.CustomerId, subscription.Plan, subscription.Reference);
    }

    public CustomerSubscription AddSubscription(int customerId, SubscriptionPlan plan, string? reference, string state = "active")
    {
        lock (_gate)
        {
            if (reference is not null && Subscriptions.Any(s => s.Subscription.Reference == reference))
            {
                throw new BillingRejectedException(new[] { "Reference: must be unique - that value has been taken." });
            }

            var id = _nextId++;
            var nextBilling = DateTimeOffset.UtcNow.AddMonths(1);
            var created = new CustomerSubscription(id, state, reference, plan.Handle, plan.Name, "family",
                plan.PriceInCents, "USD", plan.Interval, plan.IntervalUnit, nextBilling, nextBilling,
                DateTimeOffset.UtcNow, false, "remittance");
            Subscriptions.Add((customerId, created));
            return created;
        }
    }
}

using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

/// <summary>
/// In-memory billing system that, like the real one, refuses to reuse a reference.
/// </summary>
public class FakeBillingGateway : IBillingGateway
{
    private long _nextId = 100;

    public List<SubscriptionPlan> Plans { get; } = new()
    {
        new("pro", "Pro Plan", null, 29900, 1, "month", RequiresPaymentMethod: false),
        new("basic", "Basic Plan", null, 2900, 1, "month", RequiresPaymentMethod: false),
        new("card-only", "Card Plan", null, 1000, 1, "month", RequiresPaymentMethod: true)
    };

    public List<NewBillingCustomer> CustomerRequests { get; } = new();
    public Dictionary<string, BillingCustomer> Customers { get; } = new();
    public List<(long CustomerId, CustomerSubscription Subscription)> Subscriptions { get; } = new();

    /// <summary>Runs before a subscription is stored, to stand in for another instance.</summary>
    public Action<NewSubscription>? BeforeCreate { get; set; }

    /// <summary>Stores the subscription, then fails as if the response never arrived.</summary>
    public bool LoseCreateResponse { get; set; }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<SubscriptionPlan>>(Plans);

    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        lock (Customers) return Customers.GetValueOrDefault(reference);
    }

    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        lock (Customers)
        {
            CustomerRequests.Add(customer);
            if (Customers.ContainsKey(customer.Reference)) throw Taken();
            return Customers[customer.Reference] = new BillingCustomer(_nextId++, customer.Reference);
        }
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        lock (Customers) return Subscriptions.Where(s => s.CustomerId == customerId).Select(s => s.Subscription).ToList();
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(NewSubscription subscription,
        CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        BeforeCreate?.Invoke(subscription);
        var stored = Add(subscription.CustomerId, subscription.PlanHandle, subscription.Reference);
        if (LoseCreateResponse) throw new BillingException(BillingFailure.Unavailable, "timed out");
        return stored;
    }

    public CustomerSubscription Add(long customerId, string planHandle, string reference, string state = "active")
    {
        lock (Customers)
        {
            if (Subscriptions.Any(s => s.Subscription.Reference == reference)) throw Taken();

            var plan = Plans.Single(p => p.Handle == planHandle);
            var id = _nextId++;
            var subscription = new CustomerSubscription(id, reference, state, plan.Handle, plan.Name, plan.PriceInCents,
                "USD", plan.Interval, plan.IntervalUnit, DateTimeOffset.UtcNow.AddMonths(1),
                DateTimeOffset.UtcNow.AddMonths(1), DateTimeOffset.UtcNow, false);
            Subscriptions.Add((customerId, subscription));
            return subscription;
        }
    }

    public void SetState(long subscriptionId, string state)
    {
        var index = Subscriptions.FindIndex(s => s.Subscription.Id == subscriptionId);
        Subscriptions[index] = (Subscriptions[index].CustomerId, Subscriptions[index].Subscription with { State = state });
    }

    private static BillingException Taken() =>
        new(BillingFailure.Rejected, "rejected", new[] { "Reference: must be unique - that value has been taken." });
}

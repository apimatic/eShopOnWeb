using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

/// <summary>In-memory billing system that, like Maxio, refuses to reuse a reference.</summary>
public class FakeBillingGateway : IBillingGateway
{
    private int _nextId = 100;

    public List<SubscriptionPlan> Plans { get; } = new()
    {
        new("starter", "Starter", null, 1000, 1, "month", false),
        new("premium", "Premium", null, 5000, 1, "month", false),
        new("card-only", "Card Only", null, 7000, 1, "month", true)
    };

    public List<BillingCustomer> Customers { get; } = new();
    public List<(int CustomerId, Subscription Subscription)> Subscriptions { get; } = new();

    /// <summary>Makes the next create succeed on the server but lose its reply.</summary>
    public bool LoseNextSubscriptionReply { get; set; }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        return Plans;
    }

    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        lock (Customers) return Customers.FirstOrDefault(c => c.Reference == reference);
    }

    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        lock (Customers)
        {
            if (Customers.Any(c => c.Reference == customer.Reference))
                throw new BillingException(BillingFailure.Rejected, "Reference: must be unique");

            var created = new BillingCustomer(_nextId++, customer.Reference);
            Customers.Add(created);
            return created;
        }
    }

    public async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(int customerId, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        lock (Subscriptions) return Subscriptions.Where(s => s.CustomerId == customerId).Select(s => s.Subscription).ToList();
    }

    public async Task<Subscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        lock (Subscriptions) return Subscriptions.Select(s => s.Subscription).FirstOrDefault(s => s.Reference == reference);
    }

    public async Task<Subscription> CreateSubscriptionAsync(NewSubscription subscription, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        var created = Add(subscription.CustomerId, subscription.PlanHandle, subscription.Reference, "active");
        if (LoseNextSubscriptionReply)
        {
            LoseNextSubscriptionReply = false;
            throw new BillingException(BillingFailure.Unavailable, "timed out");
        }
        return created;
    }

    public Subscription Add(int customerId, string planHandle, string reference, string state)
    {
        lock (Subscriptions)
        {
            if (Subscriptions.Any(s => s.Subscription.Reference == reference))
                throw new BillingException(BillingFailure.Rejected, "Reference: must be unique");

            var plan = Plans.Single(p => p.Handle == planHandle);
            var created = new Subscription(_nextId++, reference, plan.Handle, plan.Name, plan.PriceInCents, "USD",
                plan.Interval, plan.IntervalUnit, state, DateTimeOffset.UtcNow.AddMonths(1),
                DateTimeOffset.UtcNow.AddMonths(1), false, DateTimeOffset.UtcNow);
            Subscriptions.Add((customerId, created));
            return created;
        }
    }

    public void SetState(int subscriptionId, string state)
    {
        var index = Subscriptions.FindIndex(s => s.Subscription.Id == subscriptionId);
        var (customerId, subscription) = Subscriptions[index];
        Subscriptions[index] = (customerId, subscription with { State = state });
    }
}

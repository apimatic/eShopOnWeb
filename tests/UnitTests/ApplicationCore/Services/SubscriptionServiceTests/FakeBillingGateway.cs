using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

/// <summary>In-memory billing system that, like the real one, keeps references unique for good.</summary>
internal class FakeBillingGateway : ISubscriptionBillingGateway
{
    private readonly object _sync = new();

    public List<SubscriptionPlan> Plans { get; } = new()
    {
        new("pro", "Pro", null, 29900, 1, "month", "family", false),
        new("basic", "Basic", null, 2900, 1, "month", "family", false),
        new("card-only", "Card only", null, 500, 1, "month", "family", true)
    };

    public List<BillingCustomer> Customers { get; } = new();
    public List<(long CustomerId, CustomerSubscription Subscription)> Subscriptions { get; } = new();

    /// <summary>Runs before a subscription is stored, to imitate a competing writer.</summary>
    public Action<NewSubscription>? BeforeCreateSubscription { get; set; }

    /// <summary>When set, the subscription is stored but the answer is lost.</summary>
    public bool LoseCreateResponse { get; set; }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<SubscriptionPlan>>(Plans);

    public async Task<BillingCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        lock (_sync) return Customers.SingleOrDefault(c => c.Reference == reference);
    }

    public async Task<BillingCustomer> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        lock (_sync)
        {
            if (Customers.Any(c => c.Reference == subscriber.Reference))
                throw new DuplicateBillingReferenceException(subscriber.Reference);

            var customer = new BillingCustomer(Customers.Count + 1, subscriber.Reference);
            Customers.Add(customer);
            return customer;
        }
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        await Task.Delay(5, cancellationToken);
        lock (_sync) return Subscriptions.Where(s => s.CustomerId == customerId).Select(s => s.Subscription).ToList();
    }

    public Task<CustomerSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        lock (_sync) return Task.FromResult(Subscriptions.Select(s => s.Subscription).SingleOrDefault(s => s.Reference == reference));
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(NewSubscription subscription, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        BeforeCreateSubscription?.Invoke(subscription);
        var created = Store(subscription.CustomerId, subscription.PlanHandle, subscription.Reference);

        if (LoseCreateResponse) throw new BillingUnavailableException("timed out");
        return created;
    }

    public CustomerSubscription Store(long customerId, string planHandle, string reference, string state = "active")
    {
        lock (_sync)
        {
            if (Subscriptions.Any(s => s.Subscription.Reference == reference))
                throw new DuplicateBillingReferenceException(reference);

            var plan = Plans.Single(p => p.Handle == planHandle);
            var subscription = new CustomerSubscription(Subscriptions.Count + 100, reference, state, plan.Handle, plan.Name,
                plan.ProductFamilyHandle, plan.PriceInCents, "USD", 1, "month",
                DateTimeOffset.UtcNow.AddMonths(1), DateTimeOffset.UtcNow.AddMonths(1), DateTimeOffset.UtcNow, false);
            Subscriptions.Add((customerId, subscription));
            return subscription;
        }
    }

    public void SetState(long subscriptionId, string state)
    {
        var index = Subscriptions.FindIndex(s => s.Subscription.Id == subscriptionId);
        Subscriptions[index] = (Subscriptions[index].CustomerId, Subscriptions[index].Subscription with { State = state });
    }
}

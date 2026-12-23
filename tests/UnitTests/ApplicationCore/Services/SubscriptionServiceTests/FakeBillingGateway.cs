using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

/// <summary>In-memory stand-in that enforces the same uniqueness rules as the billing system.</summary>
internal class FakeBillingGateway : IBillingGateway
{
    private long _nextId = 100;

    public Dictionary<string, BillingCustomer> Customers { get; } = new();
    public List<(long CustomerId, string Reference, CustomerSubscription Subscription)> Subscriptions { get; } = new();
    public int CustomerCreates { get; private set; }
    public int SubscriptionCreates { get; private set; }

    /// <summary>Thrown after the next subscription create has taken effect.</summary>
    public Exception? FailAfterCreatingSubscription { get; set; }

    /// <summary>Thrown instead of creating a subscription.</summary>
    public Exception? RefuseSubscription { get; set; }

    /// <summary>Simulates another process creating the customer first.</summary>
    public bool LoseCustomerRace { get; set; }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<SubscriptionPlan>>(new[]
        {
            Plan("pro", 29900),
            Plan("basic", 2900)
        });

    public async Task<BillingCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        return Customers.GetValueOrDefault(reference);
    }

    public async Task<BillingCustomer> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        if (LoseCustomerRace)
        {
            Customers[subscriber.Reference] = new BillingCustomer(_nextId++, subscriber.Reference);
        }

        if (Customers.ContainsKey(subscriber.Reference))
        {
            throw new BillingRejectedException(new[] { "Reference: must be unique" });
        }

        CustomerCreates++;
        return Customers[subscriber.Reference] = new BillingCustomer(_nextId++, subscriber.Reference);
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        return Subscriptions.Where(s => s.CustomerId == customerId).Select(s => s.Subscription).ToList();
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference,
        CancellationToken cancellationToken = default)
    {
        await Task.Delay(10, cancellationToken);
        if (RefuseSubscription is not null) throw RefuseSubscription;
        if (Subscriptions.Any(s => s.Reference == reference))
        {
            throw new BillingRejectedException(new[] { "Reference: must be unique" });
        }

        SubscriptionCreates++;
        var subscription = Add(customerId, planHandle, reference, "active");

        if (FailAfterCreatingSubscription is { } failure)
        {
            FailAfterCreatingSubscription = null;
            throw failure;
        }

        return subscription;
    }

    public CustomerSubscription Add(long customerId, string planHandle, string reference, string state)
    {
        var subscription = new CustomerSubscription(_nextId++, state, planHandle, planHandle, 2900, "USD", 1, "month",
            DateTimeOffset.UtcNow.AddMonths(1), null, false, DateTimeOffset.UtcNow);
        Subscriptions.Add((customerId, reference, subscription));
        return subscription;
    }

    public void SetState(long subscriptionId, string state)
    {
        var index = Subscriptions.FindIndex(s => s.Subscription.Id == subscriptionId);
        var entry = Subscriptions[index];
        Subscriptions[index] = (entry.CustomerId, entry.Reference, entry.Subscription with { State = state });
    }

    private static SubscriptionPlan Plan(string handle, long price) =>
        new(handle, handle, null, price, 1, "month", null, null, null, false);
}

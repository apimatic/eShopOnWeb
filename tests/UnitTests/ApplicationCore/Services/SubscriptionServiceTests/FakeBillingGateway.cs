using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

/// <summary>
/// In-memory billing system that enforces unique references the way Maxio does, and yields on every
/// call so that concurrent requests interleave.
/// </summary>
public class FakeBillingGateway : IBillingGateway
{
    private readonly object _sync = new();
    private long _nextId = 100;

    public List<BillingCustomer> Customers { get; } = new();
    public List<(long CustomerId, CustomerSubscription Subscription)> Subscriptions { get; } = new();

    /// <summary>Thrown after a subscription has been stored, like a response lost on the way back.</summary>
    public Exception? FailAfterCreate { get; set; }

    /// <summary>Thrown instead of storing a subscription.</summary>
    public Exception? FailCreate { get; set; }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        return new[]
        {
            new SubscriptionPlan("basic", "Basic", null, 2900, 1, "month", false),
            new SubscriptionPlan("pro", "Pro", null, 29900, 1, "month", false),
            new SubscriptionPlan("card-only", "Card only", null, 500, 1, "month", true)
        };
    }

    public async Task<BillingCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        await Task.Delay(5, cancellationToken);
        lock (_sync) return Customers.SingleOrDefault(c => c.Reference == reference);
    }

    public async Task<BillingCustomer> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
    {
        await Task.Delay(5, cancellationToken);
        lock (_sync)
        {
            if (Customers.Any(c => c.Reference == subscriber.Reference))
            {
                throw new BillingRejectedException(new[] { "Reference: must be unique - that value has been taken." });
            }
            var customer = new BillingCustomer(_nextId++, subscriber.Reference);
            Customers.Add(customer);
            return customer;
        }
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        await Task.Delay(5, cancellationToken);
        lock (_sync) return Subscriptions.Where(s => s.CustomerId == customerId).Select(s => s.Subscription).ToList();
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference, CancellationToken cancellationToken = default)
    {
        await Task.Delay(5, cancellationToken);
        lock (_sync)
        {
            if (FailCreate is not null) throw FailCreate;
            if (Subscriptions.Any(s => s.Subscription.Reference == reference))
            {
                throw new BillingRejectedException(new[] { "Reference: must be unique - that value has been taken." });
            }
            var subscription = Subscription(_nextId++, reference, planHandle, "active");
            Subscriptions.Add((customerId, subscription));
            if (FailAfterCreate is not null) throw FailAfterCreate;
            return subscription;
        }
    }

    public void SetState(long subscriptionId, string state)
    {
        lock (_sync)
        {
            var index = Subscriptions.FindIndex(s => s.Subscription.Id == subscriptionId);
            Subscriptions[index] = (Subscriptions[index].CustomerId, Subscriptions[index].Subscription with { State = state });
        }
    }

    private static CustomerSubscription Subscription(long id, string reference, string planHandle, string state)
        => new(id, reference, state, planHandle, planHandle, 2900, "USD", 1, "month",
            DateTimeOffset.UtcNow.AddMonths(1), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, false, "remittance");
}

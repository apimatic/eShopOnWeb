using System.Collections.Concurrent;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

/// <summary>An in-memory billing system that, like Maxio, refuses reused references.</summary>
public class FakeBillingGateway : IBillingGateway
{
    private long _nextId;

    public List<SubscriptionPlan> Plans { get; } = new()
    {
        new("pro", "Pro", null, 29900, 1, "month", false),
        new("basic", "Basic", null, 2900, 1, "month", false),
        new("card-only", "Card only", null, 999, 1, "month", true),
    };

    public ConcurrentDictionary<string, BillingCustomer> Customers { get; } = new();
    public List<CustomerSubscription> Subscriptions { get; } = new();

    /// <summary>Runs in place of the next create, to stage races and failures.</summary>
    public Func<NewSubscription, CustomerSubscription>? OnNextCreate { get; set; }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<SubscriptionPlan>>(Plans);

    public Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default) =>
        Task.FromResult(Customers.GetValueOrDefault(reference));

    public Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken = default)
    {
        var created = new BillingCustomer(Interlocked.Increment(ref _nextId), customer.Reference);
        return Customers.TryAdd(customer.Reference, created)
            ? Task.FromResult(created)
            : throw new BillingRejectedException(new[] { "Reference: must be unique - that value has been taken." });
    }

    public Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken = default)
    {
        lock (Subscriptions)
        {
            return Task.FromResult<IReadOnlyList<CustomerSubscription>>(
                Subscriptions.Where(s => s.CustomerId == customerId).ToList());
        }
    }

    public Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default)
    {
        lock (Subscriptions)
        {
            return Task.FromResult(Subscriptions.FirstOrDefault(s => s.Reference == reference));
        }
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(NewSubscription subscription,
        CancellationToken cancellationToken = default)
    {
        await Task.Delay(20, cancellationToken);

        if (OnNextCreate is { } staged)
        {
            OnNextCreate = null;
            return staged(subscription);
        }

        return Add(subscription);
    }

    public CustomerSubscription Add(NewSubscription subscription, string state = "active")
    {
        lock (Subscriptions)
        {
            if (Subscriptions.Any(s => s.Reference == subscription.Reference))
            {
                throw new BillingRejectedException(new[] { "Reference: must be unique - that value has been taken." });
            }

            var created = new CustomerSubscription(Interlocked.Increment(ref _nextId), subscription.CustomerId,
                subscription.Reference, state, subscription.PlanHandle, subscription.PlanHandle, true, 100, "USD", 1,
                "month", DateTimeOffset.UtcNow.AddMonths(1), DateTimeOffset.UtcNow);
            Subscriptions.Add(created);
            return created;
        }
    }
}

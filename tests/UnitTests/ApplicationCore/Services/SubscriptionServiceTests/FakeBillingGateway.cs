using System.Collections.Concurrent;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

/// <summary>
/// Reproduces the billing system's behavior that idempotency relies on: references are unique, forever.
/// </summary>
public class FakeBillingGateway : ISubscriptionBillingGateway
{
    private long _lastId;

    public List<SubscriptionPlan> Plans { get; } = new()
    {
        new SubscriptionPlan("basic", "Basic", null, 29m, 1, "month", false),
        new SubscriptionPlan("pro", "Pro", null, 299m, 1, "month", false),
        new SubscriptionPlan("card-only", "Card only", null, 5m, 1, "month", true)
    };

    public ConcurrentDictionary<string, (BillingCustomer Customer, NewBillingCustomer Details)> Customers { get; } = new();
    public ConcurrentDictionary<string, (long CustomerId, CustomerSubscription Subscription)> Subscriptions { get; } = new();
    public string? RejectCreatesWith { get; set; }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<SubscriptionPlan>>(Plans);

    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default)
    {
        await Task.Delay(5, cancellationToken);
        return Customers.TryGetValue(reference, out var entry) ? entry.Customer : null;
    }

    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken = default)
    {
        await Task.Delay(5, cancellationToken);
        ThrowIfRejecting();
        var created = new BillingCustomer(Interlocked.Increment(ref _lastId), customer.Reference);
        return Customers.TryAdd(customer.Reference, (created, customer)) ? created : throw ReferenceTaken();
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        await Task.Delay(5, cancellationToken);
        return Subscriptions.Values.Where(s => s.CustomerId == customerId).Select(s => s.Subscription).ToList();
    }

    public async Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default)
    {
        await Task.Delay(5, cancellationToken);
        return Subscriptions.TryGetValue(reference, out var entry) ? entry.Subscription : null;
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference, CancellationToken cancellationToken = default)
    {
        await Task.Delay(5, cancellationToken);
        ThrowIfRejecting();
        var created = new CustomerSubscription
        {
            Id = Interlocked.Increment(ref _lastId),
            Reference = reference,
            PlanHandle = planHandle,
            State = "active",
            CreatedAt = DateTimeOffset.UtcNow
        };
        return Subscriptions.TryAdd(reference, (customerId, created)) ? created : throw ReferenceTaken();
    }

    public void End(CustomerSubscription subscription)
    {
        var entry = Subscriptions[subscription.Reference!];
        Subscriptions[subscription.Reference!] = (entry.CustomerId, subscription with { State = "canceled", HasEnded = true });
    }

    private void ThrowIfRejecting()
    {
        if (RejectCreatesWith is not null)
        {
            throw new BillingRequestRejectedException(RejectCreatesWith);
        }
    }

    private static BillingRequestRejectedException ReferenceTaken() => new("Reference: must be unique - that value has been taken.");
}

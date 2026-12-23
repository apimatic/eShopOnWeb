using System.Collections.Concurrent;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

/// <summary>
/// Keeps customers and subscriptions in memory and enforces unique references, as the billing system does.
/// </summary>
internal class FakeBillingGateway : IBillingGateway
{
    private long _nextId = 100;

    public List<SubscriptionPlan> Plans { get; } = new()
    {
        Plan("basic", 29m), Plan("pro", 299m), Plan("card-only", 10m, requiresPaymentMethod: true)
    };
    public ConcurrentDictionary<string, long> Customers { get; } = new();
    public ConcurrentDictionary<string, CustomerSubscription> Subscriptions { get; } = new();

    /// <summary>Runs before a create is processed, to interleave another request.</summary>
    public Func<Task>? BeforeCreateCustomer { get; set; }
    public Func<Task>? BeforeCreateSubscription { get; set; }

    /// <summary>Thrown after a create was processed, as when its response gets lost.</summary>
    public Exception? AfterCreateSubscription { get; set; }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<SubscriptionPlan>>(Plans);

    public Task<long?> FindCustomerIdAsync(string customerReference, CancellationToken cancellationToken = default)
        => Task.FromResult(Customers.TryGetValue(customerReference, out var id) ? id : (long?)null);

    public async Task<long> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
    {
        if (BeforeCreateCustomer is not null) await BeforeCreateCustomer();
        var id = Interlocked.Increment(ref _nextId);
        return Customers.TryAdd(subscriber.BillingReference, id) ? id : throw ReferenceTaken();
    }

    public Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<CustomerSubscription>>(Subscriptions.Values.ToList());

    public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string subscriptionReference,
        CancellationToken cancellationToken = default)
    {
        if (BeforeCreateSubscription is not null) await BeforeCreateSubscription();
        var subscription = Subscription(Interlocked.Increment(ref _nextId), planHandle, "active");
        if (!Subscriptions.TryAdd(subscriptionReference, subscription)) throw ReferenceTaken();
        return AfterCreateSubscription is null ? subscription : throw AfterCreateSubscription;
    }

    public static CustomerSubscription Subscription(long id, string planHandle, string state)
        => new(id, planHandle, planHandle, 29m, "USD", 1, "month", state, DateTimeOffset.UtcNow.AddMonths(1), null, false,
            DateTimeOffset.UtcNow, null);

    private static SubscriptionPlan Plan(string handle, decimal price, bool requiresPaymentMethod = false)
        => new(handle, handle, null, price, "USD", 1, "month", requiresPaymentMethod, null, null, null, null);

    private static BillingRejectedException ReferenceTaken()
        => new(new[] { "Reference: must be unique - that value has been taken." });
}

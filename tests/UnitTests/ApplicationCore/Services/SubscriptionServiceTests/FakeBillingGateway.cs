using System.Collections.Concurrent;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

/// <summary>Behaves like the billing provider where it matters: references are unique.</summary>
internal class FakeBillingGateway : IBillingGateway
{
    private long _nextId;

    public ConcurrentDictionary<string, BillingCustomer> Customers { get; } = new();
    public ConcurrentDictionary<string, BillingSubscription> Subscriptions { get; } = new();

    public List<SubscriptionPlan> Plans { get; } = new()
    {
        Plan("pro"), Plan("basic"), Plan("card-only", requiresPaymentMethod: true)
    };

    /// <summary>The next create is stored but reported as unanswered.</summary>
    public bool LoseNextCreateResponse { get; set; }

    private static SubscriptionPlan Plan(string handle, bool requiresPaymentMethod = false) =>
        new(handle, handle, null, 1000, "USD", 1, "month", null, null, null, requiresPaymentMethod);

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<SubscriptionPlan>>(Plans);

    public Task<BillingCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default) =>
        Task.FromResult(Customers.GetValueOrDefault(reference));

    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken = default)
    {
        await Task.Delay(10, cancellationToken);
        var created = new BillingCustomer(Interlocked.Increment(ref _nextId), customer.Reference);
        return Customers.TryAdd(customer.Reference, created)
            ? created
            : throw new DuplicateBillingReferenceException(customer.Reference);
    }

    public async Task<IReadOnlyList<BillingSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        var snapshot = Subscriptions.Values.Where(s => s.CustomerId == customerId).ToList();
        await Task.Delay(10, cancellationToken);
        return snapshot;
    }

    public Task<BillingSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default) =>
        Task.FromResult(Subscriptions.GetValueOrDefault(reference));

    public async Task<BillingSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference,
        CancellationToken cancellationToken = default)
    {
        await Task.Delay(10, cancellationToken);
        var created = new BillingSubscription(Interlocked.Increment(ref _nextId), customerId, "active", reference,
            planHandle, planHandle, 1000, "USD", 1, "month", "remittance", null, null, null, DateTimeOffset.UtcNow, false);
        if (!Subscriptions.TryAdd(reference, created))
        {
            throw new DuplicateBillingReferenceException(reference);
        }

        if (LoseNextCreateResponse)
        {
            LoseNextCreateResponse = false;
            throw new BillingUnavailableException();
        }

        return created;
    }

    public void SetState(string reference, string state) =>
        Subscriptions[reference] = Subscriptions[reference] with { State = state };
}

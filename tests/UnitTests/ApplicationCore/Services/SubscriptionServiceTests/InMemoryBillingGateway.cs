using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

/// <summary>
/// Mimics the behavior of Maxio that enrollment relies on: references are unique forever.
/// </summary>
internal class InMemoryBillingGateway : IBillingGateway
{
    private long _nextId = 1;

    public List<SubscriptionPlan> Plans { get; } = new()
    {
        new("pro", "Pro", null, 299m, "USD", 1, "month", false),
        new("basic", "Basic", null, 29m, "USD", 1, "month", false),
        new("card-only", "Card only", null, 5m, "USD", 1, "month", true)
    };
    public Dictionary<string, long> Customers { get; } = new();
    public List<CustomerSubscription> Subscriptions { get; } = new();

    /// <summary>Runs before a write is processed, e.g. to let a competing request win.</summary>
    public Action? BeforeCreateCustomer { get; set; }
    public Action<string>? BeforeCreateSubscription { get; set; }
    /// <summary>Runs after a subscription was created, e.g. to lose the response.</summary>
    public Action? AfterCreateSubscription { get; set; }

    public CustomerSubscription Add(string reference, string planHandle, string state = "active")
    {
        var subscription = new CustomerSubscription(_nextId++, reference, state, planHandle, planHandle, 1m, "USD", 1, "month",
            DateTimeOffset.UtcNow.AddMonths(1), DateTimeOffset.UtcNow.AddMonths(1), false, DateTimeOffset.UtcNow);
        Subscriptions.Add(subscription);
        return subscription;
    }

    public void SetState(long id, string state)
    {
        var index = Subscriptions.FindIndex(s => s.Id == id);
        Subscriptions[index] = Subscriptions[index] with { State = state };
    }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<SubscriptionPlan>>(Plans);

    public Task<long?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default) =>
        Task.FromResult(Customers.TryGetValue(reference, out var id) ? id : (long?)null);

    public Task<long> CreateCustomerAsync(string reference, Shopper shopper, CancellationToken cancellationToken = default)
    {
        BeforeCreateCustomer?.Invoke();
        if (Customers.ContainsKey(reference))
        {
            throw new BillingRejectedException(new[] { "Reference: must be unique - that value has been taken." });
        }

        return Task.FromResult(Customers[reference] = _nextId++);
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        return Subscriptions.ToList();
    }

    public Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default) =>
        Task.FromResult(Subscriptions.SingleOrDefault(s => s.Reference == reference));

    public Task<CustomerSubscription> CreateSubscriptionAsync(string reference, long customerId, string planHandle,
        CancellationToken cancellationToken = default)
    {
        BeforeCreateSubscription?.Invoke(reference);
        if (Subscriptions.Any(s => s.Reference == reference))
        {
            throw new BillingRejectedException(new[] { "Reference: must be unique - that value has been taken." });
        }

        var subscription = Add(reference, planHandle);
        AfterCreateSubscription?.Invoke();
        return Task.FromResult(subscription);
    }
}

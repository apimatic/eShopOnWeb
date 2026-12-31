using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

/// <summary>
/// A billing system that, like the real one, keeps customer and subscription references unique.
/// </summary>
internal class FakeBillingGateway : IBillingGateway
{
    private long _nextId = 1;

    public List<SubscriptionPlan> Plans { get; } = new()
    {
        new() { Handle = "pro", Name = "Pro", Price = 299m },
        new() { Handle = "basic", Name = "Basic", Price = 29m },
        new() { Handle = "card-only", Name = "Card only", Price = 5m, RequiresPaymentMethod = true }
    };
    public Dictionary<string, long> Customers { get; } = new();
    public List<CustomerSubscription> Subscriptions { get; } = new();

    /// <summary>Runs just before a create is applied, to simulate another server getting in first.</summary>
    public Action? BeforeCreateCustomer { get; set; }
    public Action<string>? BeforeCreateSubscription { get; set; }

    /// <summary>Applies the create but loses the response.</summary>
    public bool LoseCreateResponses { get; set; }

    /// <summary>Fails the create without applying it.</summary>
    public BillingException? CreateFailure { get; set; }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<SubscriptionPlan>>(Plans);

    public async Task<long?> FindCustomerAsync(string customerReference, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        lock (this) return Customers.TryGetValue(customerReference, out var id) ? id : null;
    }

    public async Task<long> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        lock (this)
        {
            BeforeCreateCustomer?.Invoke();
            if (!Customers.TryAdd(subscriber.Reference, _nextId)) throw new BillingRejectedException();
            if (LoseCreateResponses) throw new BillingUnavailableException();
            return _nextId++;
        }
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        lock (this) return Subscriptions.ToList();
    }

    public async Task<CustomerSubscription?> FindSubscriptionAsync(string subscriptionReference, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        lock (this) return Subscriptions.SingleOrDefault(s => s.Reference == subscriptionReference);
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string subscriptionReference,
        CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        lock (this)
        {
            BeforeCreateSubscription?.Invoke(subscriptionReference);
            if (CreateFailure is not null) throw CreateFailure;
            if (Subscriptions.Any(s => s.Reference == subscriptionReference)) throw new BillingRejectedException();
            var subscription = Add(planHandle, subscriptionReference, "active");
            if (LoseCreateResponses) throw new BillingUnavailableException();
            return subscription;
        }
    }

    public CustomerSubscription Add(string planHandle, string? reference, string state, DateTimeOffset? createdAt = null)
    {
        var subscription = new CustomerSubscription
        {
            Id = _nextId++, PlanHandle = planHandle, Reference = reference, State = state, CreatedAt = createdAt
        };
        Subscriptions.Add(subscription);
        return subscription;
    }
}

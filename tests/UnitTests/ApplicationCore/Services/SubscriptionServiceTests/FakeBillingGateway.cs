using System.Collections.Concurrent;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

/// <summary>
/// Behaves like the billing system where it matters for idempotency: references are unique, also after a
/// subscription ended. The hooks simulate races and lost answers.
/// </summary>
internal class FakeBillingGateway : IBillingGateway
{
    private long _nextId;

    public List<SubscriptionPlan> Plans { get; } = new() { Plan("pro"), Plan("basic"), Plan("card-only", requiresPaymentMethod: true) };
    public ConcurrentDictionary<string, BillingCustomer> Customers { get; } = new();
    public ConcurrentDictionary<string, CustomerSubscription> Subscriptions { get; } = new();
    public NewBillingCustomer? LastNewCustomer { get; private set; }

    public Action? BeforeCreateCustomer { get; set; }
    public Action<long, string, string>? BeforeCreateSubscription { get; set; }
    public Action? AfterCreateSubscription { get; set; }

    public static SubscriptionPlan Plan(string handle, bool requiresPaymentMethod = false) =>
        new(handle, handle, null, 10m, "USD", 1, "month", null, null, requiresPaymentMethod);

    public CustomerSubscription Add(string reference, string planHandle, string state = "active")
    {
        var subscription = new CustomerSubscription(Interlocked.Increment(ref _nextId), reference, planHandle, planHandle, 10m, "USD",
            1, "month", state, DateTimeOffset.UtcNow.AddMonths(1), false, DateTimeOffset.UtcNow);
        return Subscriptions.TryAdd(reference, subscription)
            ? subscription
            : throw new BillingRejectedException(new[] { "Reference: must be unique - that value has been taken." });
    }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<SubscriptionPlan>>(Plans);

    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        await Task.Yield();
        return Customers.GetValueOrDefault(reference);
    }

    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken)
    {
        await Task.Yield();
        BeforeCreateCustomer?.Invoke();
        LastNewCustomer = customer;
        var created = new BillingCustomer(Interlocked.Increment(ref _nextId), customer.Reference);
        return Customers.TryAdd(customer.Reference, created)
            ? created
            : throw new BillingRejectedException(new[] { "Reference: must be unique - that value has been taken." });
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        await Task.Yield();
        var customer = Customers.Values.Single(c => c.Id == customerId);
        return Subscriptions.Values.Where(s => s.Reference!.StartsWith(customer.Reference)).ToList();
    }

    public async Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        await Task.Yield();
        return Subscriptions.GetValueOrDefault(reference);
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference, CancellationToken cancellationToken)
    {
        await Task.Yield();
        BeforeCreateSubscription?.Invoke(customerId, planHandle, reference);
        var created = Add(reference, planHandle);
        AfterCreateSubscription?.Invoke();
        return created;
    }
}

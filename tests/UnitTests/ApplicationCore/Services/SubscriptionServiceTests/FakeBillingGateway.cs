using System.Collections.Concurrent;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

/// <summary>In-memory gateway that, like Maxio, enforces unique references that are never released.</summary>
internal class FakeBillingGateway : IBillingGateway
{
    private int _nextId = 100;

    public List<SubscriptionPlan> Plans { get; } = new() { Plan("pro", 299m), Plan("basic", 29m) };
    public ConcurrentDictionary<string, long> Customers { get; } = new();
    public ConcurrentDictionary<string, CustomerSubscription> Subscriptions { get; } = new();

    /// <summary>Runs at the start of a create call, e.g. to simulate a concurrent request.</summary>
    public Action? BeforeCreateSubscription { get; set; }

    /// <summary>Thrown after the subscription was stored, i.e. the response got lost.</summary>
    public Exception? AfterCreateSubscription { get; set; }

    public static SubscriptionPlan Plan(string handle, decimal price, bool requiresPaymentMethod = false) => new()
    {
        Handle = handle,
        Name = handle,
        Price = price,
        Currency = "USD",
        BillingInterval = 1,
        BillingIntervalUnit = "month",
        RequiresPaymentMethod = requiresPaymentMethod
    };

    public CustomerSubscription Add(string reference, string planHandle, string state = "active")
    {
        var subscription = new CustomerSubscription
        {
            Id = Interlocked.Increment(ref _nextId),
            Reference = reference,
            PlanHandle = planHandle,
            State = state,
            IsPending = state == "pending",
            IsCurrent = state != "canceled"
        };
        return Subscriptions.TryAdd(reference, subscription) ? subscription : throw ReferenceTaken();
    }

    public void CancelAll()
    {
        foreach (var (reference, subscription) in Subscriptions)
        {
            Subscriptions[reference] = subscription with { State = "canceled", IsCurrent = false };
        }
    }

    public async Task FinishPendingAsync(string reference, bool succeeds)
    {
        await Task.Delay(400);
        if (succeeds)
        {
            Subscriptions[reference] = Subscriptions[reference] with { State = "active", IsPending = false, NextBillingAt = DateTimeOffset.UtcNow };
        }
        else
        {
            Subscriptions.TryRemove(reference, out _);
        }
    }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<SubscriptionPlan>>(Plans);

    public async Task<long?> FindCustomerIdAsync(string reference, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        return Customers.TryGetValue(reference, out var id) ? id : null;
    }

    public async Task<long> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        var id = Interlocked.Increment(ref _nextId);
        return Customers.TryAdd(customer.Reference, id) ? id : throw ReferenceTaken();
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        return Subscriptions.Values.ToList();
    }

    public async Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        return Subscriptions.TryGetValue(reference, out var subscription) ? subscription : null;
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        BeforeCreateSubscription?.Invoke();
        var subscription = Add(reference, planHandle);
        return AfterCreateSubscription is null ? subscription : throw AfterCreateSubscription;
    }

    private static BillingRejectedException ReferenceTaken() =>
        new("Reference: must be unique - that value has been taken.", isReferenceTaken: true);
}

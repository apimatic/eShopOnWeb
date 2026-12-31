using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

/// <summary>
/// In-memory billing system which, like Maxio, refuses duplicate references.
/// </summary>
public class FakeBillingGateway : IBillingGateway
{
    private readonly object _gate = new();
    private long _nextId = 1;

    public List<SubscriptionPlan> Plans { get; } = new()
    {
        new SubscriptionPlan("pro", "Pro", null, 29900, "USD", 1, "month", false),
        new SubscriptionPlan("basic", "Basic", null, 2900, "USD", 1, "month", false),
        new SubscriptionPlan("card-only", "Card only", null, 100, "USD", 1, "month", true)
    };

    public List<BillingCustomer> Customers { get; } = new();
    public List<(long CustomerId, CustomerSubscription Subscription)> Subscriptions { get; } = new();

    /// <summary>Runs before a subscription is stored, to simulate a competing process.</summary>
    public Action<long, string, string>? BeforeCreateSubscription { get; set; }

    /// <summary>When set, creating a subscription stores it and then fails, like a lost response.</summary>
    public bool LoseCreateResponse { get; set; }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<SubscriptionPlan>>(Plans);

    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        lock (_gate) return Customers.SingleOrDefault(c => c.Reference == reference);
    }

    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken = default)
    {
        await Task.Delay(5, cancellationToken);
        lock (_gate)
        {
            if (Customers.Any(c => c.Reference == customer.Reference)) throw Duplicate();
            var created = new BillingCustomer(_nextId++, customer.Reference);
            Customers.Add(created);
            return created;
        }
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        lock (_gate) return Subscriptions.Where(s => s.CustomerId == customerId).Select(s => s.Subscription).ToList();
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference,
        CancellationToken cancellationToken = default)
    {
        await Task.Delay(5, cancellationToken);
        BeforeCreateSubscription?.Invoke(customerId, planHandle, reference);
        lock (_gate)
        {
            if (Subscriptions.Any(s => s.Subscription.Reference == reference)) throw Duplicate();
            var subscription = Add(customerId, planHandle, reference, "active");
            if (LoseCreateResponse) throw new BillingUnavailableException("timed out");
            return subscription;
        }
    }

    public CustomerSubscription Add(long customerId, string planHandle, string reference, string state)
    {
        var plan = Plans.Single(p => p.Handle == planHandle);
        var subscription = new CustomerSubscription(_nextId++, reference, state, plan.Handle, plan.Name, plan.PriceInCents,
            "USD", 1, "month", DateTimeOffset.UtcNow.AddMonths(1), null, DateTimeOffset.UtcNow, false);
        Subscriptions.Add((customerId, subscription));
        return subscription;
    }

    public void SetState(long subscriptionId, string state)
    {
        var index = Subscriptions.FindIndex(s => s.Subscription.Id == subscriptionId);
        Subscriptions[index] = (Subscriptions[index].CustomerId, Subscriptions[index].Subscription with { State = state });
    }

    private static DuplicateBillingReferenceException Duplicate() =>
        new(new[] { "Reference: must be unique - that value has been taken." });
}

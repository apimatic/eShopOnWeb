using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

/// <summary>
/// In-memory billing system that, like Maxio, keeps customer and subscription references unique.
/// </summary>
public class FakeBillingGateway : ISubscriptionBillingGateway
{
    private readonly object _sync = new();
    private long _nextId = 1;

    public List<SubscriptionPlan> Plans { get; } = new()
    {
        Plan("pro"),
        Plan("basic"),
        Plan("card-only", requiresPaymentMethod: true)
    };

    public List<BillingCustomer> Customers { get; } = new();
    public List<(long CustomerId, CustomerSubscription Subscription)> Subscriptions { get; } = new();

    /// <summary>Runs before a subscription is stored; throw to simulate a failed request.</summary>
    public Action<NewSubscription>? BeforeCreateSubscription { get; set; }

    /// <summary>Thrown after a subscription is stored, as when the response is lost.</summary>
    public Exception? AfterCreateSubscription { get; set; }

    public static SubscriptionPlan Plan(string handle, bool requiresPaymentMethod = false) =>
        new(handle, handle, null, 1000, "USD", 1, "month", requiresPaymentMethod, null, null, null);

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        await Task.Yield();
        return Plans.ToList();
    }

    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        await Task.Yield();
        lock (_sync) return Customers.SingleOrDefault(c => c.Reference == reference);
    }

    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer,
        CancellationToken cancellationToken)
    {
        await Task.Yield();
        lock (_sync)
        {
            if (Customers.Any(c => c.Reference == customer.Reference)) throw Taken();
            var created = new BillingCustomer(_nextId++, customer.Reference);
            Customers.Add(created);
            return created;
        }
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken)
    {
        await Task.Yield();
        lock (_sync)
        {
            return Subscriptions.Where(s => s.CustomerId == customerId).Select(s => s.Subscription).ToList();
        }
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(NewSubscription subscription,
        CancellationToken cancellationToken)
    {
        await Task.Yield();
        BeforeCreateSubscription?.Invoke(subscription);
        var created = Store(subscription);
        if (AfterCreateSubscription is not null) throw AfterCreateSubscription;
        return created;
    }

    public CustomerSubscription Store(NewSubscription subscription, string state = "active")
    {
        lock (_sync)
        {
            if (Subscriptions.Any(s => s.Subscription.Reference == subscription.Reference)) throw Taken();
            var created = new CustomerSubscription(_nextId++, state, subscription.Reference,
                subscription.PlanHandle, subscription.PlanHandle, 1000, "USD", 1, "month",
                DateTimeOffset.UtcNow.AddMonths(1), null, null, null, DateTimeOffset.UtcNow, false, "remittance");
            Subscriptions.Add((subscription.CustomerId, created));
            return created;
        }
    }

    public void SetState(long subscriptionId, string state)
    {
        lock (_sync)
        {
            var index = Subscriptions.FindIndex(s => s.Subscription.Id == subscriptionId);
            var (customerId, subscription) = Subscriptions[index];
            Subscriptions[index] = (customerId, subscription with { State = state });
        }
    }

    private static BillingRejectedException Taken() =>
        new(new[] { "Reference: must be unique - that value has been taken." });
}

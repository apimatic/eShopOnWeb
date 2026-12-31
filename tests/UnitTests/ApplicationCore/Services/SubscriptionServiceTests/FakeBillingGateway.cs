using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

/// <summary>
/// In-memory billing system that, like Maxio, rejects a reused customer or subscription reference.
/// </summary>
internal class FakeBillingGateway : IBillingGateway
{
    private readonly object _sync = new();

    public List<SubscriptionPlan> Plans { get; } = new()
    {
        new SubscriptionPlan("pro", "Pro", null, 29900, 1, "month", false),
        new SubscriptionPlan("basic", "Basic", null, 2900, 1, "month", false),
        new SubscriptionPlan("card-only", "Card only", null, 999, 1, "month", true)
    };

    public Dictionary<string, long> Customers { get; } = new();
    public List<(long CustomerId, CustomerSubscription Subscription)> Subscriptions { get; } = new();

    /// <summary>Thrown once, after the next write has been applied: a lost response.</summary>
    public BillingException? FailNextWriteAfterApplying { get; set; }

    /// <summary>Runs before the next subscription write, as another process might.</summary>
    public Action<long, string, string>? BeforeCreateSubscription { get; set; }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        return Plans;
    }

    public async Task<long?> FindCustomerIdAsync(string reference, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        lock (_sync)
        {
            return Customers.TryGetValue(reference, out var id) ? id : null;
        }
    }

    public async Task<long> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        lock (_sync)
        {
            if (Customers.ContainsKey(subscriber.Reference))
            {
                throw new BillingException(BillingError.Rejected, "Reference: must be unique");
            }

            var id = Customers.Count + 1;
            Customers[subscriber.Reference] = id;
            ThrowPendingFailure();
            return id;
        }
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        lock (_sync)
        {
            return Subscriptions.Where(s => s.CustomerId == customerId).Select(s => s.Subscription).ToList();
        }
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        BeforeCreateSubscription?.Invoke(customerId, planHandle, reference);
        BeforeCreateSubscription = null;
        lock (_sync)
        {
            var subscription = Add(customerId, planHandle, reference);
            ThrowPendingFailure();
            return subscription;
        }
    }

    public CustomerSubscription Add(long customerId, string planHandle, string reference, string state = "active")
    {
        lock (_sync)
        {
            if (Subscriptions.Any(s => s.Subscription.Reference == reference))
            {
                throw new BillingException(BillingError.Rejected, "Reference: must be unique");
            }

            var plan = Plans.Single(p => p.Handle == planHandle);
            var subscription = new CustomerSubscription(Subscriptions.Count + 100, reference, state, plan.Handle, plan.Name,
                plan.PriceInCents, "USD", 1, "month", DateTimeOffset.UtcNow.AddMonths(1), null, false, "remittance", 0,
                DateTimeOffset.UtcNow);
            Subscriptions.Add((customerId, subscription));
            return subscription;
        }
    }

    public void SetState(long subscriptionId, string state)
    {
        var index = Subscriptions.FindIndex(s => s.Subscription.Id == subscriptionId);
        Subscriptions[index] = (Subscriptions[index].CustomerId, Subscriptions[index].Subscription with { State = state });
    }

    private void ThrowPendingFailure()
    {
        if (FailNextWriteAfterApplying is { } failure)
        {
            FailNextWriteAfterApplying = null;
            throw failure;
        }
    }
}

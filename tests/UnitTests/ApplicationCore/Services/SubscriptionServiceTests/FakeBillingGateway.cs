using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

/// <summary>
/// In-memory billing system. Like Maxio, it refuses a second customer or subscription with the same reference.
/// </summary>
internal class FakeBillingGateway : ISubscriptionBillingGateway
{
    private readonly object _sync = new();

    public List<SubscriptionPlan> Plans { get; } = new()
    {
        new("pro", "Pro", null, 29900, "USD", 1, "month", RequiresPaymentMethod: false),
        new("basic", "Basic", null, 2900, "USD", 1, "month", RequiresPaymentMethod: false),
        new("card", "Card only", null, 500, "USD", 1, "month", RequiresPaymentMethod: true)
    };

    public List<BillingCustomer> Customers { get; } = new();
    public List<(long CustomerId, CustomerSubscription Subscription)> Subscriptions { get; } = new();

    /// <summary>Makes writes take effect and then report a failure, as a timeout would.</summary>
    public bool FailAfterWrite { get; set; }

    /// <summary>Makes writes fail without taking effect.</summary>
    public BillingException? RejectWrites { get; set; }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<SubscriptionPlan>>(Plans);

    public Task<SubscriptionPlan?> FindPlanAsync(string planHandle, CancellationToken cancellationToken) =>
        Task.FromResult(Plans.FirstOrDefault(p => p.Handle.Equals(planHandle, StringComparison.OrdinalIgnoreCase)));

    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        await Task.Yield();
        lock (_sync) return Customers.FirstOrDefault(c => c.Reference == reference);
    }

    public async Task<BillingCustomer> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        await Task.Yield();
        if (RejectWrites is not null) throw RejectWrites;
        lock (_sync)
        {
            if (Customers.Any(c => c.Reference == subscriber.Reference))
            {
                throw new BillingRejectedException(new[] { "Reference: must be unique" });
            }
            var customer = new BillingCustomer(Customers.Count + 1, subscriber.Reference);
            Customers.Add(customer);
            if (FailAfterWrite) throw TimedOut();
            return customer;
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

    public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle,
        string subscriptionReference, CancellationToken cancellationToken)
    {
        await Task.Delay(10, cancellationToken);
        if (RejectWrites is not null) throw RejectWrites;
        lock (_sync)
        {
            if (Subscriptions.Any(s => s.Subscription.Reference == subscriptionReference))
            {
                throw new BillingRejectedException(new[] { "Reference: must be unique" });
            }
            var subscription = Add(customerId, planHandle, "active", subscriptionReference);
            if (FailAfterWrite) throw TimedOut();
            return subscription;
        }
    }

    public CustomerSubscription Add(long customerId, string planHandle, string state, string? reference = null)
    {
        var plan = Plans.Single(p => p.Handle == planHandle);
        var subscription = new CustomerSubscription(Subscriptions.Count + 100, state, plan.Handle, plan.Name,
            plan.PriceInCents, plan.Currency, plan.Interval, plan.IntervalUnit, DateTimeOffset.UtcNow.AddMonths(1),
            DateTimeOffset.UtcNow.AddMonths(1), DateTimeOffset.UtcNow, false, reference);
        Subscriptions.Add((customerId, subscription));
        return subscription;
    }

    private static BillingUnavailableException TimedOut() => new(BillingFailure.Timeout, "timed out");
}

using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

/// <summary>
/// In-memory billing system that, like Maxio, refuses a customer or subscription reference twice.
/// </summary>
public class FakeBillingGateway : IBillingGateway
{
    private readonly object _gate = new();
    private long _nextId = 1;

    public List<SubscriptionPlan> Plans { get; } = new()
    {
        new("pro", "Pro", null, 29900, 1, "month", false),
        new("basic", "Basic", null, 2900, 1, "month", false),
        new("card-only", "Card only", null, 100, 1, "month", true)
    };

    public List<BillingCustomer> Customers { get; } = new();
    public List<(long CustomerId, CustomerSubscription Subscription)> Subscriptions { get; } = new();

    /// <summary>Thrown by the next create-subscription call.</summary>
    public BillingException? FailNextCreate { get; set; }

    /// <summary>Whether that failing call still records the subscription, as a lost response would.</summary>
    public bool RecordBeforeFailing { get; set; }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<SubscriptionPlan>>(Plans.ToList());

    public async Task<BillingCustomer?> FindCustomerByReferenceAsync(string reference,
        CancellationToken cancellationToken)
    {
        await Task.Yield();
        lock (_gate)
        {
            return Customers.FirstOrDefault(c => c.Reference == reference);
        }
    }

    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer,
        CancellationToken cancellationToken)
    {
        await Task.Yield();
        lock (_gate)
        {
            if (Customers.Any(c => c.Reference == customer.Reference))
            {
                throw new BillingRequestRejectedException(new[] { "Reference: must be unique" });
            }

            var created = new BillingCustomer(_nextId++, customer.Reference);
            Customers.Add(created);
            return created;
        }
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken)
    {
        await Task.Yield();
        lock (_gate)
        {
            return Subscriptions.Where(s => s.CustomerId == customerId).Select(s => s.Subscription).ToList();
        }
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle,
        string reference, CancellationToken cancellationToken)
    {
        await Task.Yield();
        lock (_gate)
        {
            var failure = FailNextCreate;
            FailNextCreate = null;
            if (failure is not null && !RecordBeforeFailing)
            {
                throw failure;
            }

            var created = Add(customerId, planHandle, reference);
            return failure is null ? created : throw failure;
        }
    }

    public CustomerSubscription Add(long customerId, string planHandle, string reference, string state = "active")
    {
        if (Subscriptions.Any(s => s.Subscription.Reference == reference))
        {
            throw new BillingRequestRejectedException(new[] { "Reference: must be unique" });
        }

        var plan = Plans.Single(p => p.Handle == planHandle);
        var subscription = new CustomerSubscription(_nextId++, reference, plan.Handle, plan.Name,
            plan.PriceInCents, "USD", 1, "month", state, DateTimeOffset.UtcNow.AddMonths(1), DateTimeOffset.UtcNow);
        Subscriptions.Add((customerId, subscription));
        return subscription;
    }
}

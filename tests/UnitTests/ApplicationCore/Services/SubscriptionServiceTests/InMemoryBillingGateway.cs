using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

/// <summary>
/// Stands in for the billing system, including the rule that references are unique.
/// </summary>
public class InMemoryBillingGateway : IBillingGateway
{
    private readonly object _gate = new();
    private long _nextId = 1;

    public List<SubscriptionPlan> Plans { get; } = new()
    {
        Plan("pro", 29900),
        Plan("basic", 2900),
        Plan("card-only", 500) with { RequiresPaymentMethod = true }
    };

    public List<BillingCustomer> Customers { get; } = new();
    public List<CustomerSubscription> Subscriptions { get; } = new();

    /// <summary>Thrown by the next signup, before anything is stored.</summary>
    public Exception? FailNextSignupBeforeWrite { get; set; }

    /// <summary>Thrown by the next signup after it has been stored, like a lost response.</summary>
    public Exception? FailNextSignupAfterWrite { get; set; }

    public string NewSubscriptionState { get; set; } = "active";

    /// <summary>Runs on each listing, after the result has been taken.</summary>
    public Action? AfterList { get; set; }

    private static SubscriptionPlan Plan(string handle, long price) =>
        new(handle, handle, null, price, 1, "month", false, null, null, null);

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<SubscriptionPlan>>(Plans.ToList());

    public async Task<BillingCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        await Task.Yield();
        lock (_gate) return Customers.FirstOrDefault(c => c.Reference == reference);
    }

    public async Task<BillingCustomer> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        await Task.Yield();
        lock (_gate)
        {
            if (Customers.Any(c => c.Reference == subscriber.Reference)) throw Taken();
            var customer = new BillingCustomer(_nextId++, subscriber.Reference);
            Customers.Add(customer);
            return customer;
        }
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListCustomerSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken)
    {
        await Task.Yield();
        lock (_gate)
        {
            var result = Subscriptions.Where(s => s.CustomerId == customerId).ToList();
            AfterList?.Invoke();
            return result;
        }
    }

    public async Task<CustomerSubscription?> FindSubscriptionByReferenceAsync(string reference,
        CancellationToken cancellationToken)
    {
        await Task.Yield();
        lock (_gate) return Subscriptions.FirstOrDefault(s => s.Reference == reference);
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(NewSubscription subscription,
        CancellationToken cancellationToken)
    {
        await Task.Yield();
        lock (_gate)
        {
            if (FailNextSignupBeforeWrite is { } before)
            {
                FailNextSignupBeforeWrite = null;
                throw before;
            }

            if (Subscriptions.Any(s => s.Reference == subscription.Reference)) throw Taken();

            var created = new CustomerSubscription
            {
                Id = _nextId++,
                CustomerId = subscription.CustomerId,
                Reference = subscription.Reference,
                PlanHandle = subscription.PlanHandle,
                State = NewSubscriptionState
            };
            Subscriptions.Add(created);

            if (FailNextSignupAfterWrite is { } after)
            {
                FailNextSignupAfterWrite = null;
                throw after;
            }

            return created;
        }
    }

    private static BillingRequestRejectedException Taken() =>
        new(new[] { "Reference: must be unique - that value has been taken." });
}

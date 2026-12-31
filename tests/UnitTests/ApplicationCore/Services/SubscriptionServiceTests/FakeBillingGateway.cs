using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

/// <summary>
/// In-memory billing system that, like Maxio, refuses a reference it has already seen.
/// </summary>
internal class FakeBillingGateway : IBillingGateway
{
    private readonly object _gate = new();

    public List<SubscriptionPlan> Plans { get; } = new() { Plan("pro", 29900), Plan("basic", 2900) };
    public List<BillingCustomer> Customers { get; } = new();
    public List<CustomerSubscription> Subscriptions { get; } = new();
    public int CreateSubscriptionCalls { get; private set; }

    /// <summary>Runs before a create is applied, to simulate failures and competing writers.</summary>
    public Action<string>? OnCreateSubscription { get; set; }

    public static SubscriptionPlan Plan(string handle, long price, bool requiresPaymentMethod = false) => new()
    {
        Handle = handle,
        Name = handle,
        PriceInCents = price,
        Currency = "USD",
        Interval = 1,
        IntervalUnit = "month",
        RequiresPaymentMethod = requiresPaymentMethod
    };

    public CustomerSubscription Add(long customerId, string planHandle, string? reference, string state = "active")
    {
        var subscription = new CustomerSubscription
        {
            Id = Subscriptions.Count + 1,
            CustomerId = customerId,
            State = state,
            Reference = reference,
            PlanHandle = planHandle,
            PriceInCents = 100,
            Currency = "USD"
        };
        Subscriptions.Add(subscription);
        return subscription;
    }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<SubscriptionPlan>>(Plans);

    public Task<BillingCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult(Customers.FirstOrDefault(c => c.Reference == reference));
        }
    }

    public async Task<BillingCustomer> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        await Task.Yield();
        lock (_gate)
        {
            if (Customers.Any(c => c.Reference == subscriber.Reference))
            {
                throw new BillingRejectedException("Reference: must be unique", isDuplicateReference: true);
            }
            var customer = new BillingCustomer(Customers.Count + 1, subscriber.Reference);
            Customers.Add(customer);
            return customer;
        }
    }

    public Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<CustomerSubscription>>(
                Subscriptions.Where(s => s.CustomerId == customerId).ToList());
        }
    }

    public Task<CustomerSubscription?> FindSubscriptionByReferenceAsync(string reference,
        CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult(Subscriptions.FirstOrDefault(s => s.Reference == reference));
        }
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle,
        string reference, CancellationToken cancellationToken)
    {
        await Task.Yield();
        lock (_gate)
        {
            CreateSubscriptionCalls++;
            OnCreateSubscription?.Invoke(reference);
            if (Subscriptions.Any(s => s.Reference == reference))
            {
                throw new BillingRejectedException("Reference: must be unique", isDuplicateReference: true);
            }
            return Add(customerId, planHandle, reference);
        }
    }
}

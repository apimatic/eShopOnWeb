using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

/// <summary>
/// In-memory billing system that, like Maxio, keeps customer and subscription references unique.
/// </summary>
internal class FakeBillingGateway : IBillingGateway
{
    private readonly object _sync = new();
    private long _nextId = 1;

    public List<SubscriptionPlan> Plans { get; } = new()
    {
        new("pro", "Pro", null, 29900, 1, "month", false),
        new("basic", "Basic", null, 2900, 1, "month", false),
        new("card", "Card", null, 1000, 1, "month", true)
    };

    public List<BillingCustomer> Customers { get; } = new();
    public List<CustomerSubscription> Subscriptions { get; } = new();

    /// <summary>Thrown by the next create after the record has been stored: a lost response.</summary>
    public BillingException? FailAfterCreate { get; set; }

    /// <summary>Thrown by the next create without storing anything.</summary>
    public BillingException? FailBeforeCreate { get; set; }

    public int Lookups { get; private set; }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<SubscriptionPlan>>(Plans);

    public Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default)
    {
        lock (_sync) return Task.FromResult(Customers.SingleOrDefault(c => c.Reference == reference));
    }

    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        lock (_sync)
        {
            if (Customers.Any(c => c.Reference == customer.Reference))
            {
                throw new BillingException(BillingError.Conflict, "taken");
            }

            var created = new BillingCustomer(_nextId++, customer.Reference);
            Customers.Add(created);
            return created;
        }
    }

    public Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        lock (_sync) return Task.FromResult<IReadOnlyList<CustomerSubscription>>(
            Subscriptions.Where(s => s.CustomerId == customerId).ToList());
    }

    public Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            Lookups++;
            return Task.FromResult(Subscriptions.SingleOrDefault(s => s.Reference == reference));
        }
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference,
        CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        lock (_sync)
        {
            if (FailBeforeCreate is { } before)
            {
                FailBeforeCreate = null;
                throw before;
            }

            if (Subscriptions.Any(s => s.Reference == reference))
            {
                throw new BillingException(BillingError.Conflict, "taken");
            }

            var created = Add(customerId, planHandle, reference);
            if (FailAfterCreate is { } after)
            {
                FailAfterCreate = null;
                throw after;
            }

            return created;
        }
    }

    public CustomerSubscription Add(long customerId, string planHandle, string? reference, string state = "active")
    {
        var plan = Plans.Single(p => p.Handle == planHandle);
        var subscription = new CustomerSubscription(_nextId++, customerId, reference, state, plan.Handle, plan.Name,
            plan.PriceInCents, "USD", 1, "month", DateTimeOffset.UtcNow.AddMonths(1), null, DateTimeOffset.UtcNow);
        Subscriptions.Add(subscription);
        return subscription;
    }
}

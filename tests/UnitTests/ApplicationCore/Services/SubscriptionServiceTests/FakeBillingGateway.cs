using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

/// <summary>In-memory billing system that, like the real one, keeps references unique.</summary>
public class FakeBillingGateway : IBillingGateway
{
    private readonly object _sync = new();

    public List<SubscriptionPlan> Plans { get; } = new()
    {
        new SubscriptionPlan { Handle = "pro", Name = "Pro", PriceInCents = 29900 },
        new SubscriptionPlan { Handle = "basic", Name = "Basic", PriceInCents = 2900 },
        new SubscriptionPlan { Handle = "card-only", Name = "Card", PriceInCents = 100, RequiresPaymentMethod = true }
    };

    public List<BillingCustomer> Customers { get; } = new();
    public List<CustomerSubscription> Subscriptions { get; } = new();

    /// <summary>Thrown after the subscription is stored, as if the response got lost.</summary>
    public Exception? FailAfterCreate { get; set; }

    /// <summary>Runs just before a create, to play the part of a competing application instance.</summary>
    public Action<string>? BeforeCreate { get; set; }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<SubscriptionPlan>>(Plans);

    public Task<BillingCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        lock (_sync) return Task.FromResult(Customers.FirstOrDefault(c => c.Reference == reference));
    }

    public async Task<BillingCustomer> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        await Task.Yield();
        lock (_sync)
        {
            if (Customers.Any(c => c.Reference == subscriber.Reference))
                throw new BillingDuplicateReferenceException(subscriber.Reference);
            var customer = new BillingCustomer(Customers.Count + 1, subscriber.Reference);
            Customers.Add(customer);
            return customer;
        }
    }

    public Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken)
    {
        lock (_sync)
            return Task.FromResult<IReadOnlyList<CustomerSubscription>>(
                Subscriptions.Where(s => s.CustomerId == customerId).ToList());
    }

    public Task<CustomerSubscription?> FindSubscriptionByReferenceAsync(string reference,
        CancellationToken cancellationToken)
    {
        lock (_sync) return Task.FromResult(Subscriptions.FirstOrDefault(s => s.Reference == reference));
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle,
        string reference, CancellationToken cancellationToken)
    {
        await Task.Yield();
        BeforeCreate?.Invoke(reference);
        lock (_sync)
        {
            if (Subscriptions.Any(s => s.Reference == reference))
                throw new BillingDuplicateReferenceException(reference);
            var created = Add(customerId, planHandle, reference, "active");
            if (FailAfterCreate is not null) throw FailAfterCreate;
            return created;
        }
    }

    public CustomerSubscription Add(long customerId, string planHandle, string reference, string state)
    {
        var subscription = new CustomerSubscription
        {
            Id = Subscriptions.Count + 1,
            CustomerId = customerId,
            PlanHandle = planHandle,
            Reference = reference,
            State = state
        };
        Subscriptions.Add(subscription);
        return subscription;
    }
}

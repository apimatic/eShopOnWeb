using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

/// <summary>In-memory billing system that, like Maxio, refuses a reference it has already seen.</summary>
internal class FakeBillingGateway : IBillingGateway
{
    private readonly object _sync = new();

    public List<SubscriptionPlan> Plans { get; } = new()
    {
        new("basic-plan", "Basic Plan", null, 2900, "USD", 1, "month", false),
        new("eshop-pro", "Pro Plan", null, 29900, "USD", 1, "month", false),
        new("card-plan", "Card Plan", null, 1250, "USD", 1, "month", true)
    };

    public List<(long Id, NewBillingCustomer Customer)> Customers { get; } = new();

    public List<(long CustomerId, CustomerSubscription Subscription)> Subscriptions { get; } = new();

    /// <summary>Runs before the subscription is stored; throw to simulate a request that never arrived.</summary>
    public Action<NewSubscription>? BeforeCreate { get; set; }

    /// <summary>Thrown after the subscription is stored, as when the response is lost.</summary>
    public Exception? FailAfterCreate { get; set; }

    /// <summary>Runs on each listing, before the result is taken.</summary>
    public Action? BeforeList { get; set; }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<SubscriptionPlan>>(Plans);

    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        await Task.Yield();
        lock (_sync)
        {
            var match = Customers.FirstOrDefault(c => c.Customer.Reference == reference);
            return match.Customer is null ? null : new BillingCustomer(match.Id, reference);
        }
    }

    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken)
    {
        await Task.Yield();
        lock (_sync)
        {
            if (Customers.Any(c => c.Customer.Reference == customer.Reference))
            {
                throw new BillingRejectedException(new[] { "Reference: must be unique - that value has been taken." });
            }

            var id = Customers.Count + 1;
            Customers.Add((id, customer));
            return new BillingCustomer(id, customer.Reference);
        }
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        await Task.Yield();
        lock (_sync)
        {
            BeforeList?.Invoke();
            return Subscriptions.Where(s => s.CustomerId == customerId).Select(s => s.Subscription).ToList();
        }
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(NewSubscription subscription, CancellationToken cancellationToken)
    {
        await Task.Yield();
        BeforeCreate?.Invoke(subscription);
        var created = Add(subscription.CustomerId, subscription.PlanHandle, subscription.Reference);
        return FailAfterCreate is null ? created : throw FailAfterCreate;
    }

    public CustomerSubscription Add(long customerId, string planHandle, string? reference, string state = "active")
    {
        lock (_sync)
        {
            if (reference is not null && Subscriptions.Any(s => s.Subscription.Reference == reference))
            {
                throw new BillingRejectedException(new[] { "Reference: must be unique - that value has been taken." });
            }

            var id = Subscriptions.Count + 1;
            var created = new CustomerSubscription(id, reference, state, planHandle, planHandle, 100, "USD", 1,
                "month", DateTimeOffset.UtcNow.AddMonths(1), DateTimeOffset.UtcNow.AddSeconds(id), false, "remittance");
            Subscriptions.Add((customerId, created));
            return created;
        }
    }
}

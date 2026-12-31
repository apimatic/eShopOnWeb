using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

/// <summary>
/// Behaves like Maxio where it matters here: customer and subscription references are unique.
/// </summary>
internal class InMemoryBillingGateway : IBillingGateway
{
    private readonly object _sync = new();
    private int _nextId = 1;

    public Dictionary<string, int> Customers { get; } = new();
    public List<(int CustomerId, CustomerSubscription Subscription)> Subscriptions { get; } = new();

    /// <summary>Runs just before a write, to stand in for a competing process.</summary>
    public Action? BeforeCreateCustomer { get; set; }
    public Action? BeforeCreateSubscription { get; set; }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<SubscriptionPlan>>(new[]
        {
            new SubscriptionPlan { Handle = "pro", Name = "Pro", PriceInCents = 29900 },
            new SubscriptionPlan { Handle = "basic", Name = "Basic", PriceInCents = 2900 }
        });

    public async Task<int?> FindCustomerIdAsync(string reference, CancellationToken cancellationToken)
    {
        await Task.Yield();
        lock (_sync)
        {
            return Customers.TryGetValue(reference, out var id) ? id : null;
        }
    }

    public async Task<int> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        await Task.Yield();
        BeforeCreateCustomer?.Invoke();
        lock (_sync)
        {
            if (Customers.ContainsKey(subscriber.Reference))
            {
                throw new BillingRejectedException(new[] { "Reference: must be unique - that value has been taken." });
            }

            Customers[subscriber.Reference] = _nextId;
            return _nextId++;
        }
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(int customerId,
        CancellationToken cancellationToken)
    {
        await Task.Yield();
        lock (_sync)
        {
            return Subscriptions.Where(s => s.CustomerId == customerId).Select(s => s.Subscription).ToList();
        }
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(int customerId, string planHandle,
        string subscriptionReference, CancellationToken cancellationToken)
    {
        await Task.Yield();
        BeforeCreateSubscription?.Invoke();
        return Add(customerId, planHandle, subscriptionReference);
    }

    public CustomerSubscription Add(int customerId, string planHandle, string reference, string state = "active")
    {
        lock (_sync)
        {
            if (Subscriptions.Any(s => s.Subscription.Reference == reference))
            {
                throw new BillingRejectedException(new[] { "Reference: must be unique - that value has been taken." });
            }

            var subscription = new CustomerSubscription
            {
                Id = _nextId++,
                PlanHandle = planHandle,
                Reference = reference,
                State = state
            };
            Subscriptions.Add((customerId, subscription));
            return subscription;
        }
    }
}

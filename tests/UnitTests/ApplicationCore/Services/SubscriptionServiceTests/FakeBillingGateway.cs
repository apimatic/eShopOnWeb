using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

/// <summary>
/// In-memory billing system that enforces the same uniqueness rules as the real one:
/// customer references are unique, and an idempotency key can only be used once.
/// </summary>
public class FakeBillingGateway : IBillingGateway
{
    private readonly object _sync = new();
    private readonly HashSet<string> _usedKeys = new();

    public List<BillingCustomer> Customers { get; } = new();
    public List<(long CustomerId, CustomerSubscription Subscription)> Subscriptions { get; } = new();

    public List<SubscriptionPlan> Plans { get; } = new()
    {
        new SubscriptionPlan { Handle = "pro", Name = "Pro", PriceInCents = 29900 },
        new SubscriptionPlan { Handle = "basic", Name = "Basic", PriceInCents = 2900 },
        new SubscriptionPlan { Handle = "carded", Name = "Carded", PriceInCents = 100, RequiresPaymentMethod = true }
    };

    /// <summary>Runs in place of the normal create; lets a test inject a failure.</summary>
    public Func<long, string, CustomerSubscription>? OnCreateSubscription { get; set; }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<SubscriptionPlan>>(Plans);

    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        lock (_sync) return Customers.FirstOrDefault(c => c.Reference == reference);
    }

    public async Task<BillingCustomer> CreateCustomerAsync(string reference, SubscriberProfile profile,
        CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        lock (_sync)
        {
            if (Customers.Any(c => c.Reference == reference))
            {
                throw new BillingRejectedException(new[] { "Reference: must be unique - that value has been taken." });
            }

            var customer = new BillingCustomer(Customers.Count + 1, reference);
            Customers.Add(customer);
            return customer;
        }
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        lock (_sync) return Subscriptions.Where(s => s.CustomerId == customerId).Select(s => s.Subscription).ToList();
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        lock (_sync)
        {
            if (!_usedKeys.Add(idempotencyKey)) throw new BillingDuplicateRequestException();

            return OnCreateSubscription?.Invoke(customerId, planHandle) ?? Add(customerId, planHandle);
        }
    }

    public CustomerSubscription Add(long customerId, string planHandle, string state = "active")
    {
        var subscription = new CustomerSubscription { Id = Subscriptions.Count + 1, PlanHandle = planHandle, State = state };
        Subscriptions.Add((customerId, subscription));
        return subscription;
    }
}

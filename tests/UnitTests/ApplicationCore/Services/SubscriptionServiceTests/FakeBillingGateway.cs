using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

/// <summary>In-memory billing system that, like Maxio, refuses duplicate references.</summary>
internal class FakeBillingGateway : IBillingGateway
{
    private readonly object _sync = new();

    public Dictionary<string, long> Customers { get; } = new();
    public List<(long CustomerId, CustomerSubscription Subscription)> Subscriptions { get; } = new();

    public List<SubscriptionPlan> Plans { get; } = new()
    {
        Plan("pro", 29900),
        Plan("basic", 2900),
        Plan("card-only", 100) with { RequiresPaymentMethod = true }
    };

    /// <summary>Runs inside the next subscription write, before it is applied. Lets a test simulate a race or outage.</summary>
    public Action<long, string, string>? OnNextCreateSubscription { get; set; }

    private static SubscriptionPlan Plan(string handle, long price) =>
        new(handle, handle, null, price, "USD", 1, "month", null, null, null, null, false);

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<SubscriptionPlan>>(Plans);

    public Task<long?> FindCustomerIdAsync(string reference, CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            return Task.FromResult(Customers.TryGetValue(reference, out var id) ? id : (long?)null);
        }
    }

    public async Task<long> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken = default)
    {
        await Task.Delay(10, cancellationToken);
        lock (_sync)
        {
            if (Customers.ContainsKey(customer.Reference))
            {
                throw new BillingRejectedException(new[] { "Reference: must be unique" });
            }

            return Customers[customer.Reference] = Customers.Count + 1;
        }
    }

    public Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            return Task.FromResult<IReadOnlyList<CustomerSubscription>>(
                Subscriptions.Where(s => s.CustomerId == customerId).Select(s => s.Subscription).ToList());
        }
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference,
        CancellationToken cancellationToken = default)
    {
        await Task.Delay(10, cancellationToken);
        var hook = OnNextCreateSubscription;
        OnNextCreateSubscription = null;
        hook?.Invoke(customerId, planHandle, reference);

        return Add(customerId, planHandle, reference);
    }

    public CustomerSubscription Add(long customerId, string planHandle, string reference, string state = "active")
    {
        lock (_sync)
        {
            if (Subscriptions.Any(s => s.Subscription.Reference == reference))
            {
                throw new BillingRejectedException(new[] { "Reference: must be unique" });
            }

            var subscription = new CustomerSubscription(Subscriptions.Count + 1, reference, planHandle, planHandle, 100, "USD",
                1, "month", state, null, DateTimeOffset.UtcNow, false);
            Subscriptions.Add((customerId, subscription));
            return subscription;
        }
    }

    public void Cancel(long subscriptionId)
    {
        var index = Subscriptions.FindIndex(s => s.Subscription.Id == subscriptionId);
        var (customerId, subscription) = Subscriptions[index];
        Subscriptions[index] = (customerId, subscription with { State = "canceled" });
    }
}

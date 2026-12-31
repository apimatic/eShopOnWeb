using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

internal class FakeBillingGateway : IBillingGateway
{
    public List<SubscriptionPlan> Plans { get; } = new()
    {
        new("pro", "Pro", null, 29900, 1, "month", false),
        new("basic", "Basic", null, 2900, 1, "month", false),
        new("card", "Card", null, 500, 1, "month", true)
    };

    public List<BillingCustomer> Customers { get; } = new();
    public List<CustomerSubscription> Subscriptions { get; } = new();
    public List<string> Tokens { get; } = new();

    /// <summary>Runs in place of the next create calls, one entry per call.</summary>
    public Queue<Func<string, BillingException>> CreateFailures { get; } = new();

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        return Plans;
    }

    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default)
    {
        await Task.Delay(5, cancellationToken);
        return Customers.SingleOrDefault(c => c.Reference == reference);
    }

    public Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken = default)
    {
        var created = new BillingCustomer(Customers.Count + 1, customer.Reference);
        Customers.Add(created);
        return Task.FromResult(created);
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken = default)
    {
        await Task.Delay(5, cancellationToken);
        return Subscriptions.ToList();
    }

    public Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string uniquenessToken,
        CancellationToken cancellationToken = default)
    {
        Tokens.Add(uniquenessToken);
        if (CreateFailures.TryDequeue(out var failure))
        {
            throw failure(planHandle);
        }

        return Task.FromResult(Add(planHandle, "active"));
    }

    public CustomerSubscription Add(string planHandle, string state)
    {
        var subscription = new CustomerSubscription(Subscriptions.Count + 1, state, planHandle, planHandle, 2900, "USD",
            1, "month", DateTimeOffset.UtcNow.AddMonths(1), null, DateTimeOffset.UtcNow, false);
        Subscriptions.Add(subscription);
        return subscription;
    }
}

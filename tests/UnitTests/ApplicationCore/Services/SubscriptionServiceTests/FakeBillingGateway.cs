using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

/// <summary>
/// In-memory billing system with the two uniqueness rules the real one enforces.
/// </summary>
internal class FakeBillingGateway : IBillingGateway
{
    public List<SubscriptionPlan> Plans { get; } = new()
    {
        new("pro", "Pro", null, 29900, 1, "month", false),
        new("basic", "Basic", null, 2900, 1, "month", false),
        new("card-only", "Card only", null, 999, 1, "month", true)
    };

    public List<BillingCustomer> Customers { get; } = new();
    public List<CustomerSubscription> Subscriptions { get; } = new();

    /// <summary>Thrown by the next create-subscription call, after or instead of storing it.</summary>
    public Exception? FailNextCreate { get; set; }
    public bool StoreBeforeFailing { get; set; }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<SubscriptionPlan>>(Plans.ToList());

    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        return Customers.SingleOrDefault(c => c.Reference == reference);
    }

    public async Task<BillingCustomer> CreateCustomerAsync(string reference, string firstName, string lastName,
        string email, CancellationToken cancellationToken = default)
    {
        await Task.Delay(10, cancellationToken);
        if (Customers.Any(c => c.Reference == reference))
        {
            throw new BillingRejectedException(new[] { "Reference: must be unique." });
        }

        var customer = new BillingCustomer(Customers.Count + 1, reference);
        Customers.Add(customer);
        return customer;
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        return Subscriptions.ToList();
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle,
        string reference, CancellationToken cancellationToken = default)
    {
        await Task.Delay(10, cancellationToken);
        var failure = FailNextCreate;
        FailNextCreate = null;
        if (failure is not null && !StoreBeforeFailing) throw failure;

        if (Subscriptions.Any(s => s.Reference == reference))
        {
            throw new BillingRejectedException(new[] { "Reference: must be unique." });
        }

        var subscription = Subscription(Subscriptions.Count + 1, "active", planHandle, reference);
        Subscriptions.Add(subscription);
        return failure is null ? subscription : throw failure;
    }

    public static CustomerSubscription Subscription(long id, string state, string planHandle, string? reference) =>
        new(id, state, planHandle, planHandle, 29900, "USD", 1, "month",
            DateTimeOffset.UtcNow.AddMonths(1), null, DateTimeOffset.UtcNow, "remittance", reference);
}

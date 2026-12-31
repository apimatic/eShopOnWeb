using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

/// <summary>
/// In-memory billing system that, like the real one, keeps customer and subscription references unique.
/// </summary>
public class FakeBillingGateway : IBillingGateway
{
    public const string Family = "family";

    public List<SubscriptionPlan> Plans { get; } = new()
    {
        Plan("pro", 29900),
        Plan("basic", 2900),
        Plan("card-only", 500, requiresPaymentMethod: true)
    };

    public List<(long Id, string Reference)> Customers { get; } = new();
    public List<CustomerSubscription> Subscriptions { get; } = new();

    /// <summary>Runs before a subscription is stored; used to simulate races and failures.</summary>
    public Action<long, string, string>? BeforeCreateSubscription { get; set; }

    /// <summary>Thrown after a subscription has been stored, as when the response is lost.</summary>
    public Exception? FailAfterCreateSubscription { get; set; }

    private long _nextId = 100;

    public string CatalogHandle => Family;

    public static SubscriptionPlan Plan(string handle, long price, bool requiresPaymentMethod = false) =>
        new(handle, handle, null, price, "USD", 1, "month", requiresPaymentMethod);

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<SubscriptionPlan>>(Plans.ToList());

    public async Task<long?> FindCustomerIdAsync(string reference, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        lock (Customers)
        {
            return Customers.Where(c => c.Reference == reference).Select(c => (long?)c.Id).SingleOrDefault();
        }
    }

    public async Task<long> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        lock (Customers)
        {
            if (Customers.Any(c => c.Reference == subscriber.Reference))
            {
                throw new BillingRejectedException(new[] { "Reference: must be unique" }, isDuplicateReference: true);
            }
            var id = ++_nextId;
            Customers.Add((id, subscriber.Reference));
            return id;
        }
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        lock (Subscriptions)
        {
            return Subscriptions.Where(s => s.CustomerId == customerId).ToList();
        }
    }

    public Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default)
    {
        lock (Subscriptions)
        {
            return Task.FromResult(Subscriptions.SingleOrDefault(s => s.Reference == reference));
        }
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference,
        CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        BeforeCreateSubscription?.Invoke(customerId, planHandle, reference);
        var created = Add(customerId, planHandle, reference);
        if (FailAfterCreateSubscription != null)
        {
            throw FailAfterCreateSubscription;
        }
        return created;
    }

    public CustomerSubscription Add(long customerId, string planHandle, string reference, string state = "active",
        string family = Family)
    {
        lock (Subscriptions)
        {
            if (Subscriptions.Any(s => s.Reference == reference))
            {
                throw new BillingRejectedException(new[] { "Reference: must be unique" }, isDuplicateReference: true);
            }
            var id = ++_nextId;
            var subscription = new CustomerSubscription(id, customerId, reference, planHandle, planHandle, family, state,
                29900, "USD", 1, "month", DateTimeOffset.UtcNow.AddMonths(1), null, DateTimeOffset.UtcNow);
            Subscriptions.Add(subscription);
            return subscription;
        }
    }
}

using System.Collections.Concurrent;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

/// <summary>
/// In-memory billing system which, like Maxio, refuses a reference that is already in use.
/// </summary>
public class FakeBillingGateway : IBillingGateway
{
    private readonly ConcurrentDictionary<string, BillingCustomer> _customers = new();
    private readonly ConcurrentDictionary<string, CustomerSubscription> _subscriptions = new();
    private long _ids;

    public List<SubscriptionPlan> Plans { get; } = new()
    {
        new("pro", "Pro", null, 29900, 1, "month", false),
        new("basic", "Basic", null, 2900, 1, "month", false),
        new("card-only", "Card only", null, 100, 1, "month", true)
    };

    public IReadOnlyCollection<CustomerSubscription> Subscriptions => _subscriptions.Values.ToList();
    public int CustomerCount => _customers.Count;

    /// <summary>Throws after the subscription has been stored, as when the response is lost.</summary>
    public bool LoseCreateResponse { get; set; }

    /// <summary>Throws without storing anything.</summary>
    public bool FailCreate { get; set; }

    /// <summary>Hides subscriptions from the listing, as when another instance creates one just after we list.</summary>
    public bool ListIsStale { get; set; }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<SubscriptionPlan>>(Plans);

    public Task<BillingCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken) =>
        Task.FromResult(_customers.GetValueOrDefault(reference));

    public Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken)
    {
        var created = new BillingCustomer(Interlocked.Increment(ref _ids), customer.Reference);
        return _customers.TryAdd(customer.Reference, created)
            ? Task.FromResult(created)
            : throw new BillingException(BillingError.Rejected, "Reference taken");
    }

    public Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<CustomerSubscription>>(ListIsStale
            ? new List<CustomerSubscription>()
            : _subscriptions.Values.Where(s => s.CustomerId == customerId).ToList());

    public Task<CustomerSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken) =>
        Task.FromResult(_subscriptions.GetValueOrDefault(reference));

    public async Task<CustomerSubscription> CreateSubscriptionAsync(NewBillingSubscription subscription, CancellationToken cancellationToken)
    {
        await Task.Delay(10, cancellationToken);
        if (FailCreate) throw new BillingException(BillingError.Unavailable, "Down");

        var plan = Plans.Single(p => p.Handle == subscription.PlanHandle);
        var created = new CustomerSubscription(Interlocked.Increment(ref _ids), subscription.CustomerId, subscription.Reference,
            plan.Handle, plan.Name, plan.PriceInCents, "USD", 1, "month", "active",
            DateTimeOffset.UtcNow.AddMonths(1), DateTimeOffset.UtcNow.AddMonths(1), DateTimeOffset.UtcNow, false, "remittance");
        if (!_subscriptions.TryAdd(subscription.Reference, created))
        {
            throw new BillingException(BillingError.Rejected, "Reference taken");
        }

        return LoseCreateResponse ? throw new BillingException(BillingError.Unavailable, "Timed out") : created;
    }

    public void SetState(string reference, string state) =>
        _subscriptions[reference] = _subscriptions[reference] with { State = state };
}

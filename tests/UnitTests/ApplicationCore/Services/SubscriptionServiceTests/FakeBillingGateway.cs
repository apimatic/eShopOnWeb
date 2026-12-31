using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

/// <summary>
/// In-memory billing system that, like the real one, rejects a reused customer or subscription reference.
/// </summary>
public class FakeBillingGateway : IBillingGateway
{
    private readonly object _gate = new();
    private readonly Dictionary<string, BillingCustomer> _customers = new();
    private readonly List<(long CustomerId, string Reference, CustomerSubscription Subscription)> _subscriptions = new();
    private long _nextId = 1;

    public List<SubscriptionPlan> Plans { get; } = new()
    {
        new("basic", "Basic", null, 2900, "USD", 1, "month", false),
        new("pro", "Pro", null, 29900, "USD", 1, "month", false),
        new("card-only", "Card only", null, 1000, "USD", 1, "month", true)
    };

    public int CustomerCount => _customers.Count;

    public int SubscriptionCount => _subscriptions.Count;

    /// <summary>Makes the next N subscription lists come back empty, as if a concurrent write was not yet seen.</summary>
    public int StaleListResponses { get; set; }

    /// <summary>Makes subscription lookups by reference find nothing.</summary>
    public bool HideFromLookup { get; set; }

    public void SetState(long subscriptionId, string state)
    {
        var index = _subscriptions.FindIndex(s => s.Subscription.Id == subscriptionId);
        var entry = _subscriptions[index];
        _subscriptions[index] = entry with { Subscription = entry.Subscription with { State = state } };
    }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<SubscriptionPlan>>(Plans);

    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        lock (_gate)
        {
            return _customers.GetValueOrDefault(reference);
        }
    }

    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        lock (_gate)
        {
            if (_customers.ContainsKey(customer.Reference))
            {
                throw new DuplicateBillingReferenceException(customer.Reference);
            }

            return _customers[customer.Reference] = new BillingCustomer(_nextId++, customer.Reference);
        }
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        lock (_gate)
        {
            if (StaleListResponses > 0)
            {
                StaleListResponses--;
                return Array.Empty<CustomerSubscription>();
            }

            return _subscriptions.Where(s => s.CustomerId == customerId).Select(s => s.Subscription).ToList();
        }
    }

    public Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default) =>
        Task.FromResult(HideFromLookup
            ? null
            : _subscriptions.Where(s => s.Reference == reference).Select(s => s.Subscription).SingleOrDefault());

    public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference,
        CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        lock (_gate)
        {
            if (_subscriptions.Any(s => s.Reference == reference))
            {
                throw new DuplicateBillingReferenceException(reference);
            }

            var plan = Plans.Single(p => p.Handle == planHandle);
            var created = new CustomerSubscription(_nextId++, "active", plan.Handle, plan.Name, plan.PriceInCents,
                plan.Currency, plan.Interval, plan.IntervalUnit, DateTimeOffset.UtcNow.AddMonths(1),
                DateTimeOffset.UtcNow.AddMonths(1), DateTimeOffset.UtcNow, false, "remittance");
            _subscriptions.Add((customerId, reference, created));
            return created;
        }
    }
}

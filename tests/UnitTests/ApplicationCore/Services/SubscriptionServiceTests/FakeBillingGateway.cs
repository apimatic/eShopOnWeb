using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

/// <summary>
/// An in-memory stand-in for the billing provider: it holds customers and subscriptions by reference,
/// counts the writes it receives and can be told to fail a call before or after it "landed".
/// </summary>
internal sealed class FakeBillingGateway : ISubscriptionBillingGateway
{
    private readonly object _gate = new();
    private int _nextId = 1000;

    public List<SubscriptionPlan> Plans { get; } = new()
    {
        new SubscriptionPlan("plan-a", "Plan A", null, 2900, 1, "month", RequiresPaymentMethod: false),
        new SubscriptionPlan("plan-b", "Plan B", null, 29900, 1, "month", RequiresPaymentMethod: false),
        new SubscriptionPlan("plan-card", "Card Plan", null, 1250, 1, "month", RequiresPaymentMethod: true),
    };

    public bool CatalogTruncated { get; set; }

    public Dictionary<string, BillingCustomer> Customers { get; } = new();
    public Dictionary<string, BillingSubscription> Subscriptions { get; } = new();

    public List<NewBillingCustomer> CreateCustomerCalls { get; } = new();
    public List<NewBillingSubscription> CreateSubscriptionCalls { get; } = new();
    public int FindSubscriptionCalls { get; private set; }

    /// <summary>How long a create takes — widens the window concurrent callers race in.</summary>
    public TimeSpan CreateDelay { get; set; } = TimeSpan.Zero;

    public Exception? FailCreateCustomerWith { get; set; }
    public bool CreateCustomerLandsDespiteFailure { get; set; }
    public Exception? FailCreateSubscriptionWith { get; set; }
    public bool CreateSubscriptionLandsDespiteFailure { get; set; }
    public Exception? FailFindCustomerWith { get; set; }
    public Exception? FailFindSubscriptionWith { get; set; }

    public Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken) =>
        Task.FromResult(new PlanCatalog(Plans.ToList(), CatalogTruncated));

    public Task<BillingCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (FailFindCustomerWith is not null) throw FailFindCustomerWith;
            return Task.FromResult(Customers.GetValueOrDefault(reference));
        }
    }

    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken)
    {
        lock (_gate) CreateCustomerCalls.Add(customer);
        await Task.Delay(CreateDelay, cancellationToken);
        lock (_gate)
        {
            if (FailCreateCustomerWith is not null && !CreateCustomerLandsDespiteFailure) throw FailCreateCustomerWith;
            var created = new BillingCustomer(_nextId++, customer.Reference);
            Customers[customer.Reference] = created;
            if (FailCreateCustomerWith is not null) throw FailCreateCustomerWith;
            return created;
        }
    }

    public Task<BillingSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            FindSubscriptionCalls++;
            if (FailFindSubscriptionWith is not null) throw FailFindSubscriptionWith;
            return Task.FromResult(Subscriptions.GetValueOrDefault(reference));
        }
    }

    public async Task<BillingSubscription> CreateSubscriptionAsync(NewBillingSubscription subscription, CancellationToken cancellationToken)
    {
        lock (_gate) CreateSubscriptionCalls.Add(subscription);
        await Task.Delay(CreateDelay, cancellationToken);
        lock (_gate)
        {
            if (FailCreateSubscriptionWith is not null && !CreateSubscriptionLandsDespiteFailure) throw FailCreateSubscriptionWith;
            var created = AddSubscription(subscription.Reference, subscription.PlanHandle);
            if (FailCreateSubscriptionWith is not null) throw FailCreateSubscriptionWith;
            return created;
        }
    }

    public Task<IReadOnlyList<BillingSubscription>?> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (Customers.Values.All(c => c.Id != customerId))
            {
                return Task.FromResult<IReadOnlyList<BillingSubscription>?>(null);
            }

            return Task.FromResult<IReadOnlyList<BillingSubscription>?>(Subscriptions.Values.ToList());
        }
    }

    public BillingSubscription AddSubscription(string reference, string planHandle)
    {
        var plan = Plans.First(p => p.Handle == planHandle);
        var subscription = new BillingSubscription(
            _nextId++, reference, "active", plan.Handle, plan.Name, plan.PriceInCents, "USD", "remittance",
            plan.Interval, plan.IntervalUnit,
            NextBillingAt: new DateTimeOffset(2026, 2, 15, 0, 0, 0, TimeSpan.Zero),
            CurrentPeriodEndsAt: new DateTimeOffset(2026, 2, 15, 0, 0, 0, TimeSpan.Zero),
            ActivatedAt: new DateTimeOffset(2026, 1, 15, 0, 0, 0, TimeSpan.Zero),
            CreatedAt: new DateTimeOffset(2026, 1, 15, 0, 0, 0, TimeSpan.Zero));
        Subscriptions[reference] = subscription;
        return subscription;
    }
}

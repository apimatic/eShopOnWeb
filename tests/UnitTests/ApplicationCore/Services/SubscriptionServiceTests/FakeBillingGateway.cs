using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

/// <summary>
/// Behaves like the billing system where it matters: references are unique, and stay taken after a
/// subscription is canceled.
/// </summary>
internal sealed class FakeBillingGateway : IBillingGateway
{
    private readonly object _sync = new();

    public List<SubscriptionPlan> Plans { get; } = new()
    {
        new("pro", "Pro Plan", null, 29900, "USD", 1, "month", false),
        new("basic", "Basic Plan", null, 2900, "USD", 1, "month", false),
        new("card", "Card Plan", null, 1000, "USD", 1, "month", true),
    };

    public Dictionary<string, long> Customers { get; } = new();
    public List<BillingSubscription> Subscriptions { get; } = new();
    public int SubscriptionCreateCalls { get; private set; }

    /// <summary>Simulates a write that lands, but whose answer never arrives.</summary>
    public bool LoseNextCreateResponse { get; set; }

    /// <summary>Makes reads stale, as they are for a request racing another instance.</summary>
    public int StaleSubscriptionLists { get; set; }

    public Exception? CreateFailure { get; set; }

    /// <summary>How many reads by reference still see a new subscription as "pending".</summary>
    public int PendingReads { get; set; }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        await Task.Yield();
        return Plans;
    }

    public async Task<long?> FindCustomerIdAsync(string reference, CancellationToken cancellationToken)
    {
        await Task.Yield();
        lock (_sync) return Customers.TryGetValue(reference, out var id) ? id : null;
    }

    public async Task<long> CreateCustomerAsync(string reference, Subscriber subscriber,
        CancellationToken cancellationToken)
    {
        await Task.Yield();
        lock (_sync)
        {
            if (Customers.ContainsKey(reference)) throw ReferenceTaken();
            return Customers[reference] = 100 + Customers.Count;
        }
    }

    public async Task<IReadOnlyList<BillingSubscription>> ListSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken)
    {
        await Task.Yield();
        lock (_sync)
        {
            if (StaleSubscriptionLists > 0)
            {
                StaleSubscriptionLists--;
                return new List<BillingSubscription>();
            }

            return Subscriptions.Where(s => s.CustomerId == customerId).ToList();
        }
    }

    public async Task<BillingSubscription?> FindSubscriptionAsync(string reference,
        CancellationToken cancellationToken)
    {
        await Task.Yield();
        lock (_sync)
        {
            var found = Subscriptions.SingleOrDefault(s => s.Reference == reference);
            return found is not null && PendingReads-- > 0 ? found with { State = "pending" } : found;
        }
    }

    public async Task<BillingSubscription> CreateSubscriptionAsync(long customerId, string planHandle,
        string reference, CancellationToken cancellationToken)
    {
        await Task.Yield();
        lock (_sync)
        {
            SubscriptionCreateCalls++;
            if (CreateFailure is not null) throw CreateFailure;
            if (Subscriptions.Any(s => s.Reference == reference)) throw ReferenceTaken();

            var created = Add(customerId, planHandle, "active", reference);
            if (LoseNextCreateResponse)
            {
                LoseNextCreateResponse = false;
                throw new BillingUnavailableException("timed out");
            }

            return created;
        }
    }

    public BillingSubscription Add(long customerId, string planHandle, string state, string? reference)
    {
        var plan = Plans.Single(p => p.Handle == planHandle);
        var subscription = new BillingSubscription(1000 + Subscriptions.Count, customerId, state, plan.Handle,
            plan.Name, plan.PriceInCents, plan.Currency, plan.Interval, plan.IntervalUnit,
            DateTimeOffset.UtcNow.AddMonths(1), DateTimeOffset.UtcNow.AddMonths(1), DateTimeOffset.UtcNow,
            false, reference);
        Subscriptions.Add(subscription);
        return subscription;
    }

    private static BillingRejectedException ReferenceTaken() =>
        new(new[] { "Reference: must be unique - that value has been taken." });
}

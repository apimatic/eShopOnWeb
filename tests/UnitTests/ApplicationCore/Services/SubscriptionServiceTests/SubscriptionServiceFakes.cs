using System.Collections.Concurrent;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

/// <summary>A clock the test moves by hand. Timers still run on real time, so short waits work.</summary>
public sealed class ManualClock : TimeProvider
{
    private DateTimeOffset _now = new(2026, 12, 23, 10, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

/// <summary>Claims in memory with the same two refusals the real store gives: duplicate key, stale write.</summary>
public sealed class InMemoryClaimStore : IBillingClaimStore
{
    private readonly ConcurrentDictionary<string, (BillingClaimStatus Status, long? ProviderId, DateTimeOffset UpdatedAt, string Stamp, BillingClaim Template)> _rows = new();

    public int Count => _rows.Count;

    public BillingClaimStatus? StatusOf(string id) => _rows.TryGetValue(id, out var row) ? row.Status : null;

    public long? ProviderIdOf(string id) => _rows.TryGetValue(id, out var row) ? row.ProviderId : null;

    public Task<bool> TryAddAsync(BillingClaim claim, CancellationToken cancellationToken) =>
        Task.FromResult(_rows.TryAdd(claim.Id, Snapshot(claim)));

    public Task<BillingClaim?> FindAsync(string id, CancellationToken cancellationToken)
    {
        if (!_rows.TryGetValue(id, out var row))
        {
            return Task.FromResult<BillingClaim?>(null);
        }

        // A detached copy carrying the stored state and stamp, like a no-tracking read.
        var copy = row.Template.Kind == BillingClaimKind.Customer
            ? BillingClaim.ForCustomer(row.Template.BuyerId, row.Template.Reference, row.Template.CreatedAt)
            : BillingClaim.ForSubscription(row.Template.BuyerId, row.Template.Reference, row.Template.ProductHandle!, row.Template.CreatedAt);
        if (row.Status == BillingClaimStatus.Completed) copy.Complete(row.ProviderId!.Value, row.UpdatedAt);
        if (row.Status == BillingClaimStatus.Unknown) copy.MarkUnknown(row.UpdatedAt);
        typeof(BillingClaim).GetProperty(nameof(BillingClaim.ConcurrencyStamp))!.SetValue(copy, row.Stamp);
        return Task.FromResult<BillingClaim?>(copy);
    }

    public Task<bool> TryUpdateAsync(BillingClaim claim, CancellationToken cancellationToken)
    {
        if (!_rows.TryGetValue(claim.Id, out var current) || current.Stamp != claim.ConcurrencyStamp)
        {
            return Task.FromResult(false);
        }

        claim.RenewConcurrencyStamp();
        return Task.FromResult(_rows.TryUpdate(claim.Id, Snapshot(claim), current));
    }

    public Task<bool> TryDeleteAsync(BillingClaim claim, CancellationToken cancellationToken)
    {
        if (!_rows.TryGetValue(claim.Id, out var current) || current.Stamp != claim.ConcurrencyStamp)
        {
            return Task.FromResult(false);
        }

        return Task.FromResult(_rows.TryRemove(new KeyValuePair<string, (BillingClaimStatus, long?, DateTimeOffset, string, BillingClaim)>(claim.Id, current)));
    }

    private static (BillingClaimStatus, long?, DateTimeOffset, string, BillingClaim) Snapshot(BillingClaim claim) =>
        (claim.Status, claim.ProviderId, claim.UpdatedAt, claim.ConcurrencyStamp, claim);
}

/// <summary>A billing provider in memory, with switches for the ways a write can go wrong.</summary>
public sealed class FakeBillingGateway : ISubscriptionBillingGateway
{
    private readonly object _gate = new();
    private readonly Dictionary<string, BillingCustomer> _customers = new();
    private readonly Dictionary<string, BillingSubscription> _subscriptions = new();
    private long _nextId = 100;

    public List<SubscriptionPlan> Plans { get; } = new()
    {
        new SubscriptionPlan("basic-plan", "Basic Plan", null, 2900, 1, "month", false),
        new SubscriptionPlan("eshop-pro", "Pro Plan", null, 29900, 1, "month", false)
    };

    public bool PlansTruncated { get; set; }
    public int CreateCustomerCalls { get; private set; }
    public int CreateSubscriptionCalls { get; private set; }
    public int CustomerCount { get { lock (_gate) return _customers.Count; } }
    public int SubscriptionCount { get { lock (_gate) return _subscriptions.Count; } }

    /// <summary>How long a create takes; lets two requests overlap.</summary>
    public TimeSpan CreateDelay { get; set; } = TimeSpan.Zero;

    /// <summary>Thrown by the next subscription create instead of storing anything.</summary>
    public Exception? FailSubscriptionCreateBeforeWrite { get; set; }

    /// <summary>Thrown by the next subscription create after the subscription was stored (the answer is lost).</summary>
    public Exception? FailSubscriptionCreateAfterWrite { get; set; }

    /// <summary>Thrown by the next customer create instead of storing anything.</summary>
    public Exception? FailCustomerCreateBeforeWrite { get; set; }

    /// <summary>Makes subscription lookups fail once a create has been attempted: the re-read is unreachable too.</summary>
    public Exception? FailSubscriptionLookup { get; set; }

    /// <summary>When set, a subscription create never answers until its token is cancelled.</summary>
    public bool HangSubscriptionCreate { get; set; }

    public void SeedCustomer(string reference)
    {
        lock (_gate) _customers[reference] = new BillingCustomer(_nextId++, reference);
    }

    public Task<SubscriptionPlanList> ListPlansAsync(CancellationToken cancellationToken) =>
        Task.FromResult(new SubscriptionPlanList(Plans.ToList(), PlansTruncated));

    public Task<BillingCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate) return Task.FromResult(_customers.GetValueOrDefault(reference));
    }

    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken)
    {
        lock (_gate) CreateCustomerCalls++;
        await Task.Delay(CreateDelay, cancellationToken);
        if (FailCustomerCreateBeforeWrite is { } failure)
        {
            FailCustomerCreateBeforeWrite = null;
            throw failure;
        }

        lock (_gate)
        {
            if (_customers.ContainsKey(customer.Reference))
            {
                throw new BillingProviderException(BillingFailureKind.Rejected, "rejected", 422, new[] { "Reference must be unique" });
            }

            return _customers[customer.Reference] = new BillingCustomer(_nextId++, customer.Reference);
        }
    }

    public Task<BillingSubscription?> FindSubscriptionByReferenceAsync(string reference, long customerId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (FailSubscriptionLookup is { } failure && CreateSubscriptionCalls > 0) throw failure;
        lock (_gate) return Task.FromResult(_subscriptions.GetValueOrDefault(reference));
    }

    public async Task<BillingSubscription> CreateSubscriptionAsync(NewBillingSubscription subscription, CancellationToken cancellationToken)
    {
        lock (_gate) CreateSubscriptionCalls++;
        if (HangSubscriptionCreate)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }

        await Task.Delay(CreateDelay, cancellationToken);
        if (FailSubscriptionCreateBeforeWrite is { } before)
        {
            FailSubscriptionCreateBeforeWrite = null;
            throw before;
        }

        BillingSubscription created;
        lock (_gate)
        {
            var plan = Plans.Single(p => p.Handle == subscription.ProductHandle);
            created = _subscriptions[subscription.Reference] = new BillingSubscription(_nextId++, subscription.Reference, "active",
                plan.Handle, plan.Name, plan.PriceInCents, "USD", plan.Interval, plan.IntervalUnit,
                DateTimeOffset.Parse("2027-01-23T10:00:00Z"), DateTimeOffset.Parse("2027-01-23T10:00:00Z"), null, null);
        }

        if (FailSubscriptionCreateAfterWrite is { } after)
        {
            FailSubscriptionCreateAfterWrite = null;
            throw after;
        }

        return created;
    }

    public Task<IReadOnlyList<BillingSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        lock (_gate) return Task.FromResult<IReadOnlyList<BillingSubscription>>(_subscriptions.Values.ToList());
    }
}

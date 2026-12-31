using System.Collections.Concurrent;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

/// <summary>
/// Holds customers and subscriptions like the provider does, accepting duplicates so that tests can detect them.
/// </summary>
public class FakeBillingGateway : IBillingGateway
{
    private int _nextId = 100;

    public ConcurrentQueue<BillingCustomer> Customers { get; } = new();
    public ConcurrentQueue<CustomerSubscription> Subscriptions { get; } = new();
    public List<SubscriptionPlan> Plans { get; } =
    [
        new("pro", "Pro", null, 29900, "USD", 1, "month", false),
        new("basic", "Basic", null, 2900, "USD", 1, "month", false),
        new("card-only", "Card only", null, 100, "USD", 1, "month", true)
    ];
    public bool PlansTruncated { get; set; }
    public int CreateSubscriptionCalls;
    public TimeSpan CreateDelay { get; set; }

    /// <summary>Thrown by the next create of each kind, after storing the resource if <see cref="ApplyBeforeFailing"/>.</summary>
    public Exception? CustomerFailure { get; set; }
    public Exception? SubscriptionFailure { get; set; }
    public bool ApplyBeforeFailing { get; set; }
    public Exception? FindFailure { get; set; }

    public static BillingException Failure(BillingErrorKind kind) => new(kind, kind.ToString());

    public Task<SubscriptionPlanList> ListPlansAsync(CancellationToken cancellationToken) =>
        Task.FromResult(new SubscriptionPlanList(Plans, PlansTruncated));

    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        await Task.Yield();
        return Customers.FirstOrDefault(c => c.Reference == reference);
    }

    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer)
    {
        await Task.Delay(CreateDelay);
        var created = new BillingCustomer(Interlocked.Increment(ref _nextId), customer.Reference);
        var failure = CustomerFailure;
        CustomerFailure = null;
        if (failure is null || ApplyBeforeFailing) Customers.Enqueue(created);
        return failure is null ? created : throw failure;
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(int customerId, CancellationToken cancellationToken)
    {
        await Task.Yield();
        return Subscriptions.ToList();
    }

    public async Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        await Task.Yield();
        if (FindFailure is not null) throw FindFailure;
        return Subscriptions.FirstOrDefault(s => s.Reference == reference);
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(int customerId, string planHandle, string reference)
    {
        Interlocked.Increment(ref CreateSubscriptionCalls);
        await Task.Delay(CreateDelay);
        var created = Subscription(Interlocked.Increment(ref _nextId), planHandle, reference);
        var failure = SubscriptionFailure;
        SubscriptionFailure = null;
        if (failure is null || ApplyBeforeFailing) Subscriptions.Enqueue(created);
        return failure is null ? created : throw failure;
    }

    public static CustomerSubscription Subscription(int id, string planHandle, string? reference, bool ended = false) =>
        new(id, reference, planHandle, planHandle, 29900, "USD", 1, "month", ended ? "canceled" : "active", ended,
            null, null, false, null);
}

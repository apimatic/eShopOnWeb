using System.Collections.Concurrent;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

/// <summary>
/// In-memory billing system that, like Maxio, refuses duplicate references. Every call yields, so
/// unprotected check-then-create sequences really do interleave.
/// </summary>
public class FakeBillingGateway : IBillingGateway
{
    private readonly object _sync = new();
    private long _nextId = 100;

    public List<SubscriptionPlan> Plans { get; } = new()
    {
        new("pro", "Pro", null, 29900, 1, "month", false, null, null, null),
        new("basic", "Basic", null, 2900, 1, "month", false, null, null, null),
        new("card-only", "Card only", null, 500, 1, "month", true, null, null, null)
    };

    public ConcurrentDictionary<string, BillingCustomer> Customers { get; } = new();

    public List<(long CustomerId, CustomerSubscription Subscription)> Subscriptions { get; } = new();

    /// <summary>Stores the next subscription and then reports a failure, like a reply lost in transit.</summary>
    public bool LoseNextReply { get; set; }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        return Plans;
    }

    public async Task<SubscriptionPlan?> FindPlanAsync(string planHandle, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        return Plans.FirstOrDefault(p => p.Handle == planHandle);
    }

    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default)
    {
        await Task.Delay(5, cancellationToken);
        return Customers.GetValueOrDefault(reference);
    }

    public async Task<BillingCustomer> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
    {
        await Task.Delay(5, cancellationToken);
        var customer = new BillingCustomer(Interlocked.Increment(ref _nextId), subscriber.Reference);
        return Customers.TryAdd(subscriber.Reference, customer)
            ? customer
            : throw new BillingException(BillingErrorKind.Rejected, "Reference: must be unique - that value has been taken.");
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken = default)
    {
        await Task.Delay(5, cancellationToken);
        lock (_sync)
        {
            return Subscriptions.Where(s => s.CustomerId == customerId).Select(s => s.Subscription).ToList();
        }
    }

    public async Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        lock (_sync)
        {
            return Subscriptions.Select(s => s.Subscription).FirstOrDefault(s => s.Reference == reference);
        }
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference,
        CancellationToken cancellationToken = default)
    {
        await Task.Delay(5, cancellationToken);
        lock (_sync)
        {
            if (Subscriptions.Any(s => s.Subscription.Reference == reference))
            {
                throw new BillingException(BillingErrorKind.Rejected, "Reference: must be unique - that value has been taken.");
            }

            var subscription = Subscription(Interlocked.Increment(ref _nextId), planHandle, "active", reference);
            Subscriptions.Add((customerId, subscription));

            if (LoseNextReply)
            {
                LoseNextReply = false;
                throw new BillingException(BillingErrorKind.Unavailable, "Timed out.");
            }
            return subscription;
        }
    }

    public static CustomerSubscription Subscription(long id, string planHandle, string state, string? reference = null,
        bool isCatalogPlan = true) =>
        new(id, reference, state, planHandle, planHandle, isCatalogPlan, 100, "USD", 1, "month",
            null, DateTimeOffset.UnixEpoch.AddSeconds(id), false, "remittance");
}

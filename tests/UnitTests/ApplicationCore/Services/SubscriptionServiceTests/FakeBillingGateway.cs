using System.Collections.Concurrent;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

/// <summary>
/// Behaves like Maxio where it matters for idempotency: a reference is claimed atomically and rejected when
/// taken, while the record behind it only becomes visible once the request that created it completes.
/// </summary>
public class FakeBillingGateway : IBillingGateway
{
    private readonly ConcurrentDictionary<string, byte> _claimedReferences = new(StringComparer.OrdinalIgnoreCase);
    private long _nextId;

    public ConcurrentDictionary<string, BillingCustomer> Customers { get; } = new(StringComparer.OrdinalIgnoreCase);
    public ConcurrentDictionary<string, Subscription> Subscriptions { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<NewBillingCustomer> CreatedCustomers { get; } = new();
    public TimeSpan CreateDuration { get; set; } = TimeSpan.Zero;
    public BillingRequestRejectedException? RejectSubscriptionsWith { get; set; }

    public List<SubscriptionPlan> Plans { get; } = new()
    {
        new SubscriptionPlan { Handle = "pro", Name = "Pro", Price = 299 },
        new SubscriptionPlan { Handle = "basic", Name = "Basic", Price = 29 },
        new SubscriptionPlan { Handle = "card", Name = "Card", Price = 5, RequiresPaymentMethod = true }
    };

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<SubscriptionPlan>>(Plans);

    public Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default) =>
        Task.FromResult(Customers.GetValueOrDefault(reference));

    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken = default)
    {
        Claim(customer.Reference);
        await Task.Delay(CreateDuration, cancellationToken);
        lock (CreatedCustomers)
        {
            CreatedCustomers.Add(customer);
        }
        return Customers[customer.Reference] = new BillingCustomer(Interlocked.Increment(ref _nextId));
    }

    public Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Subscription>>(Subscriptions.Values.ToList());

    public Task<Subscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default) =>
        Task.FromResult(Subscriptions.GetValueOrDefault(reference));

    public async Task<Subscription> CreateSubscriptionAsync(NewSubscription subscription, CancellationToken cancellationToken = default)
    {
        if (RejectSubscriptionsWith is not null)
        {
            throw RejectSubscriptionsWith;
        }

        Claim(subscription.Reference);
        var created = new Subscription
        {
            Id = Interlocked.Increment(ref _nextId),
            Reference = subscription.Reference,
            PlanHandle = subscription.PlanHandle,
            State = "pending",
            CreatedAt = DateTimeOffset.UtcNow
        };
        await Task.Delay(CreateDuration / 2, cancellationToken);
        Subscriptions[subscription.Reference] = created;
        await Task.Delay(CreateDuration / 2, cancellationToken);
        return Subscriptions[subscription.Reference] = created with { State = "active" };
    }

    public void SetState(string reference, string state) => Subscriptions[reference] = Subscriptions[reference] with { State = state };

    private void Claim(string reference)
    {
        if (!_claimedReferences.TryAdd(reference, 0))
        {
            throw new BillingRequestRejectedException("Reference: must be unique - that value has been taken.");
        }
    }
}

using System.Collections.Concurrent;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

/// <summary>
/// Billing system stand-in with the two guarantees the subscribe flow relies on: customer
/// and subscription references are unique, and stay taken after a subscription ends.
/// </summary>
public sealed class InMemoryBillingGateway : IBillingGateway
{
    private readonly object _sync = new();
    private long _nextId = 1000;

    public List<SubscriptionPlan> Plans { get; } = new()
    {
        Plan("basic-plan", 2900),
        Plan("eshop-pro", 29900, isDefault: true)
    };

    public List<BillingCustomer> Customers { get; } = new();
    public List<BillingSubscription> Subscriptions { get; } = new();
    public ConcurrentQueue<string> Calls { get; } = new();

    /// <summary>Delay inside the create calls, to widen race windows.</summary>
    public TimeSpan CreateDelay { get; set; } = TimeSpan.Zero;

    public static SubscriptionPlan Plan(string handle, long priceInCents, bool isDefault = false, bool requiresPaymentMethod = false)
    {
        return new SubscriptionPlan(handle.GetHashCode(), handle, handle, null, priceInCents, "USD", 1, "month",
            null, null, null, null, requiresPaymentMethod, isDefault);
    }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        Calls.Enqueue(nameof(ListPlansAsync));
        return Task.FromResult<IReadOnlyList<SubscriptionPlan>>(Plans.ToList());
    }

    public Task<BillingCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        Calls.Enqueue(nameof(FindCustomerByReferenceAsync));
        lock (_sync)
        {
            return Task.FromResult(Customers.FirstOrDefault(c => SameReference(c.Reference, reference)));
        }
    }

    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken = default)
    {
        Calls.Enqueue(nameof(CreateCustomerAsync));
        await Task.Delay(CreateDelay, cancellationToken);
        lock (_sync)
        {
            if (Customers.Any(c => SameReference(c.Reference, customer.Reference)))
            {
                throw new BillingValidationException("Reference: must be unique - that value has been taken.");
            }

            var created = new BillingCustomer(_nextId++, customer.Reference, customer.Email);
            Customers.Add(created);
            return created;
        }
    }

    public Task<IReadOnlyList<BillingSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        Calls.Enqueue(nameof(ListCustomerSubscriptionsAsync));
        lock (_sync)
        {
            return Task.FromResult<IReadOnlyList<BillingSubscription>>(Subscriptions.Where(s => s.CustomerId == customerId).ToList());
        }
    }

    public Task<BillingSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        Calls.Enqueue(nameof(FindSubscriptionByReferenceAsync));
        lock (_sync)
        {
            return Task.FromResult(Subscriptions.FirstOrDefault(s => SameReference(s.Reference, reference)));
        }
    }

    public async Task<BillingSubscription> CreateSubscriptionAsync(NewBillingSubscription subscription, CancellationToken cancellationToken = default)
    {
        Calls.Enqueue(nameof(CreateSubscriptionAsync));
        await Task.Delay(CreateDelay, cancellationToken);
        lock (_sync)
        {
            if (Subscriptions.Any(s => SameReference(s.Reference, subscription.Reference)))
            {
                throw new BillingValidationException("Reference: must be unique - that value has been taken.");
            }

            var plan = Plans.Single(p => p.Handle == subscription.PlanHandle);
            var now = DateTimeOffset.UtcNow;
            var created = new BillingSubscription(_nextId++, SubscriptionStates.Active, subscription.Reference,
                subscription.CustomerId, plan.Id, plan.Handle, plan.Name, plan.PriceInCents, plan.Currency,
                plan.Interval, plan.IntervalUnit, now, now.AddMonths(1), now.AddMonths(1), now, now, null);
            Subscriptions.Add(created);
            return created;
        }
    }

    public int CountCalls(string name) => Calls.Count(c => c == name);

    public void Cancel(long subscriptionId)
    {
        lock (_sync)
        {
            var index = Subscriptions.FindIndex(s => s.Id == subscriptionId);
            Subscriptions[index] = Subscriptions[index] with
            {
                State = SubscriptionStates.Canceled,
                CanceledAt = DateTimeOffset.UtcNow,
                NextBillingAt = null
            };
        }
    }

    private static bool SameReference(string? left, string? right)
    {
        return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    }
}

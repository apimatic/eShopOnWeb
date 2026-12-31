using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

/// <summary>
/// Behaves like Maxio where it matters: references are unique and case-insensitive, stay taken after a
/// subscription ends, and signups are visible as "pending" to others while in progress.
/// </summary>
public class FakeBillingProvider : IBillingProvider
{
    private readonly object _lock = new();
    private readonly TimeSpan _signupDuration;
    private long _nextId = 1;

    public FakeBillingProvider(TimeSpan signupDuration = default)
    {
        _signupDuration = signupDuration;
    }

    public List<BillingPlan> Plans { get; } = new()
    {
        new BillingPlan("pro", "Pro", null, 299m, "USD", 1, "month"),
        new BillingPlan("basic", "Basic", null, 29m, "USD", 1, "month"),
        new BillingPlan("card-only", "Card only", null, 5m, "USD", 1, "month") { RequiresPaymentMethod = true }
    };

    public List<BillingCustomer> Customers { get; } = new();
    public List<BillingSubscription> Subscriptions { get; } = new();

    public async Task<IReadOnlyList<BillingPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        return Plans;
    }

    public async Task<BillingCustomer?> FindCustomerAsync(string customerReference, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        lock (_lock)
        {
            return Customers.SingleOrDefault(c => IsSame(c.Reference, customerReference));
        }
    }

    public async Task<BillingCustomer?> TryCreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        lock (_lock)
        {
            if (Customers.Any(c => IsSame(c.Reference, subscriber.Reference)))
            {
                return null;
            }
            var customer = new BillingCustomer(_nextId++, subscriber.Reference);
            Customers.Add(customer);
            return customer;
        }
    }

    public async Task<IReadOnlyList<BillingSubscription>> ListSubscriptionsAsync(BillingCustomer customer, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        lock (_lock)
        {
            return Subscriptions.Where(s => s.Reference?.StartsWith(customer.Reference) != false).ToList();
        }
    }

    public async Task<BillingSubscription?> FindSubscriptionAsync(string subscriptionReference, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        lock (_lock)
        {
            return Subscriptions.SingleOrDefault(s => IsSame(s.Reference, subscriptionReference));
        }
    }

    public async Task<BillingSubscription?> TryCreateSubscriptionAsync(BillingCustomer customer, BillingPlan plan, string subscriptionReference, CancellationToken cancellationToken = default)
    {
        BillingSubscription subscription;
        lock (_lock)
        {
            if (Subscriptions.Any(s => IsSame(s.Reference, subscriptionReference)))
            {
                return null;
            }
            subscription = new BillingSubscription(_nextId++, "pending") { Reference = subscriptionReference, PlanHandle = plan.Handle, Price = plan.Price };
            Subscriptions.Add(subscription);
        }

        await Task.Delay(_signupDuration, cancellationToken);
        return SetState(subscription.Id, "active");
    }

    public BillingSubscription SetState(long id, string state)
    {
        lock (_lock)
        {
            var index = Subscriptions.FindIndex(s => s.Id == id);
            return Subscriptions[index] = Subscriptions[index] with { State = state };
        }
    }

    private static bool IsSame(string? left, string? right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}

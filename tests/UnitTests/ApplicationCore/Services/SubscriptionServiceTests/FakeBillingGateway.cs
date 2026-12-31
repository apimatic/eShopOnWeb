using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

/// <summary>
/// In-memory billing system that, like the real one, refuses duplicate customer and subscription references.
/// </summary>
public class FakeBillingGateway : IBillingGateway
{
    private readonly object _sync = new();
    public List<BillingCustomer> Customers { get; } = new();
    public List<CustomerSubscription> Subscriptions { get; } = new();

    /// <summary>The next create succeeds but its response is lost.</summary>
    public bool LoseNextSubscriptionResponse { get; set; }

    /// <summary>Hides existing subscriptions from listing, as another instance racing this one would see.</summary>
    public bool StaleList { get; set; }

    public List<SubscriptionPlan> Plans { get; } = new()
    {
        new("pro", "Pro", null, 29900, 1, "month", false),
        new("basic", "Basic", null, 2900, 1, "month", false),
        new("card-only", "Card Only", null, 999, 1, "month", true)
    };

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<SubscriptionPlan>>(Plans.ToList());

    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        lock (_sync) return Customers.FirstOrDefault(c => c.Reference == reference);
    }

    public async Task<BillingCustomer> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        lock (_sync)
        {
            if (Customers.Any(c => c.Reference == subscriber.CustomerReference))
            {
                throw new BillingValidationException(new[] { "Reference: must be unique." });
            }
            var customer = new BillingCustomer(Customers.Count + 1, subscriber.CustomerReference);
            Customers.Add(customer);
            return customer;
        }
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        lock (_sync) return StaleList ? new List<CustomerSubscription>() : Subscriptions.Where(s => s.CustomerId == customerId).ToList();
    }

    public async Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        lock (_sync) return Subscriptions.FirstOrDefault(s => s.Reference == reference);
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(NewSubscription subscription, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        lock (_sync)
        {
            if (Subscriptions.Any(s => s.Reference == subscription.Reference))
            {
                throw new BillingValidationException(new[] { "Reference: must be unique." });
            }

            var created = new CustomerSubscription(Subscriptions.Count + 100, subscription.Reference, subscription.CustomerId,
                subscription.PlanHandle, subscription.PlanHandle, "active", 29900, "USD", 1, "month",
                DateTimeOffset.UtcNow.AddMonths(1), DateTimeOffset.UtcNow.AddMonths(1), DateTimeOffset.UtcNow, false);
            Subscriptions.Add(created);

            if (LoseNextSubscriptionResponse)
            {
                LoseNextSubscriptionResponse = false;
                throw new BillingUnavailableException("Timed out.");
            }
            return created;
        }
    }

    public void SetState(long id, string state)
    {
        var index = Subscriptions.FindIndex(s => s.Id == id);
        Subscriptions[index] = Subscriptions[index] with { State = state };
    }
}

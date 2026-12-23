using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

/// <summary>
/// In-memory billing system which, like Maxio, refuses to use a customer or subscription reference twice.
/// </summary>
internal class FakeBillingGateway : ISubscriptionBillingGateway
{
    private readonly object _gate = new();
    private long _nextId = 1;

    public List<SubscriptionPlan> Plans { get; } = new() { Plan("pro", 29900), Plan("basic", 2900), Plan("card", 500, requiresPayment: true) };
    public List<BillingCustomer> Customers { get; } = new();
    public List<CustomerSubscription> Subscriptions { get; } = new();

    /// <summary>Runs just before the next subscription create, to simulate another caller getting in first.</summary>
    public Action<NewSubscription>? BeforeCreateSubscription { get; set; }

    /// <summary>Makes the next subscription create succeed but lose its response.</summary>
    public bool LoseNextCreateResponse { get; set; }

    /// <summary>Makes the next customer create lose a race against another caller.</summary>
    public bool LoseNextCustomerRace { get; set; }

    private static SubscriptionPlan Plan(string handle, long price, bool requiresPayment = false) =>
        new(handle, handle, null, price, "USD", 1, "month", 0, null, null, requiresPayment);

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<SubscriptionPlan>>(Plans);

    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        lock (_gate) return Customers.FirstOrDefault(c => c.Reference == reference);
    }

    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        lock (_gate)
        {
            if (LoseNextCustomerRace)
            {
                LoseNextCustomerRace = false;
                Customers.Add(new BillingCustomer(_nextId++, customer.Reference));
            }

            if (Customers.Any(c => c.Reference == customer.Reference)) throw Taken();

            var created = new BillingCustomer(_nextId++, customer.Reference);
            Customers.Add(created);
            return created;
        }
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        lock (_gate) return Subscriptions.Where(s => s.CustomerId == customerId).ToList();
    }

    public async Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        lock (_gate) return Subscriptions.FirstOrDefault(s => s.Reference == reference);
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(NewSubscription subscription, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        var hook = BeforeCreateSubscription;
        BeforeCreateSubscription = null;
        hook?.Invoke(subscription);

        lock (_gate)
        {
            if (Subscriptions.Any(s => s.Reference == subscription.Reference)) throw Taken();

            var created = Add(subscription.CustomerId, subscription.PlanHandle, subscription.Reference);
            if (LoseNextCreateResponse)
            {
                LoseNextCreateResponse = false;
                throw new BillingException(BillingErrorKind.Unavailable, "Timed out.");
            }

            return created;
        }
    }

    public CustomerSubscription Add(long customerId, string planHandle, string? reference, string state = "active")
    {
        var subscription = new CustomerSubscription
        {
            Id = _nextId++,
            CustomerId = customerId,
            PlanHandle = planHandle,
            Reference = reference,
            State = state,
            CreatedAt = DateTimeOffset.UnixEpoch.AddSeconds(_nextId)
        };
        Subscriptions.Add(subscription);
        return subscription;
    }

    public void SetState(long subscriptionId, string state)
    {
        var index = Subscriptions.FindIndex(s => s.Id == subscriptionId);
        Subscriptions[index] = Subscriptions[index] with { State = state };
    }

    private static BillingException Taken() => new(BillingErrorKind.Rejected, "Reference has been taken.");
}

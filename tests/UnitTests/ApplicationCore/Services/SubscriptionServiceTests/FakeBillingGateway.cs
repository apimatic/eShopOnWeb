using System.Collections.Concurrent;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

/// <summary>
/// In-memory stand-in for the billing system. It enforces the two guarantees the real system
/// gives - one customer per reference, and rejection of a repeated duplicate-request token - and
/// lets tests inject faults at each call.
/// </summary>
internal sealed class FakeBillingGateway : IBillingGateway
{
    private readonly object _sync = new();
    private readonly List<BillingCustomer> _customers = new();
    private readonly List<(string CustomerId, BillingSubscription Subscription)> _subscriptions = new();
    private readonly HashSet<string> _seenTokens = new();
    private int _nextId = 1000;

    public List<SubscriptionPlan> Plans { get; } = new()
    {
        Plan("basic-plan", "Basic Plan", 2900),
        Plan("eshop-pro", "Pro Plan", 29900)
    };

    public ConcurrentQueue<string> Calls { get; } = new();
    public List<string> TokensReceived { get; } = new();
    public List<NewBillingCustomer> CustomersCreated { get; } = new();

    /// <summary>Artificial latency of write calls, to widen race windows.</summary>
    public TimeSpan WriteDelay { get; set; } = TimeSpan.Zero;

    /// <summary>Invoked instead of creating a customer; return null to fall through to the default behaviour.</summary>
    public Func<NewBillingCustomer, BillingCustomer?>? OnCreateCustomer { get; set; }

    /// <summary>Invoked before a subscription is created; throw to simulate a failure.</summary>
    public Action<string, string, string>? BeforeCreateSubscription { get; set; }

    /// <summary>Invoked after a subscription has been stored; throw to simulate a lost response.</summary>
    public Action<BillingSubscription>? AfterCreateSubscription { get; set; }

    public int CustomerCount { get { lock (_sync) { return _customers.Count; } } }

    public IReadOnlyList<BillingSubscription> AllSubscriptions
    {
        get { lock (_sync) { return _subscriptions.Select(s => s.Subscription).ToList(); } }
    }

    public static SubscriptionPlan Plan(string handle, string name, long priceInCents) =>
        new(Id: handle + "-id", Handle: handle, Name: name, Description: null, PriceInCents: priceInCents, Interval: 1,
            IntervalUnit: "month", TrialPriceInCents: null, TrialInterval: null, TrialIntervalUnit: null,
            SetupFeeInCents: null, RequiresPaymentMethod: false);

    public BillingCustomer SeedCustomer(string reference)
    {
        lock (_sync)
        {
            var customer = new BillingCustomer((_nextId++).ToString(), reference, reference);
            _customers.Add(customer);
            return customer;
        }
    }

    public BillingSubscription SeedSubscription(string customerId, string planHandle, string state, DateTimeOffset? createdAt = null)
    {
        lock (_sync)
        {
            var subscription = NewSubscription((_nextId++).ToString(), planHandle, state, createdAt ?? DateTimeOffset.UtcNow);
            _subscriptions.Add((customerId, subscription));
            return subscription;
        }
    }

    public void SetState(string subscriptionId, string state)
    {
        lock (_sync)
        {
            var index = _subscriptions.FindIndex(s => s.Subscription.Id == subscriptionId);
            _subscriptions[index] = (_subscriptions[index].CustomerId, _subscriptions[index].Subscription with { State = state });
        }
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
            return Task.FromResult(_customers.FirstOrDefault(c => c.Reference == reference));
        }
    }

    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken = default)
    {
        Calls.Enqueue(nameof(CreateCustomerAsync));
        await Task.Delay(WriteDelay, cancellationToken);

        var scripted = OnCreateCustomer?.Invoke(customer);
        if (scripted is not null)
        {
            return scripted;
        }

        lock (_sync)
        {
            if (_customers.Any(c => c.Reference == customer.Reference))
            {
                throw new BillingRejectedException(new[] { "Reference: must be unique - that value has been taken." });
            }

            var created = new BillingCustomer((_nextId++).ToString(), customer.Reference, customer.Email);
            _customers.Add(created);
            CustomersCreated.Add(customer);
            return created;
        }
    }

    public Task<IReadOnlyList<BillingSubscription>> ListSubscriptionsAsync(string customerId, CancellationToken cancellationToken = default)
    {
        Calls.Enqueue(nameof(ListSubscriptionsAsync));
        lock (_sync)
        {
            return Task.FromResult<IReadOnlyList<BillingSubscription>>(
                _subscriptions.Where(s => s.CustomerId == customerId).Select(s => s.Subscription).ToList());
        }
    }

    public Task<BillingSubscription?> GetSubscriptionAsync(string subscriptionId, CancellationToken cancellationToken = default)
    {
        Calls.Enqueue(nameof(GetSubscriptionAsync));
        lock (_sync)
        {
            return Task.FromResult(_subscriptions.Select(s => s.Subscription).FirstOrDefault(s => s.Id == subscriptionId));
        }
    }

    public async Task<BillingSubscription> CreateSubscriptionAsync(string customerReference, string planHandle, string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        Calls.Enqueue(nameof(CreateSubscriptionAsync));

        // Like the real system, the token is consumed as soon as the request is received,
        // whatever its outcome turns out to be.
        lock (_sync)
        {
            TokensReceived.Add(idempotencyKey);
            if (!_seenTokens.Add(idempotencyKey))
            {
                throw new DuplicateBillingRequestException();
            }
        }

        BeforeCreateSubscription?.Invoke(customerReference, planHandle, idempotencyKey);
        await Task.Delay(WriteDelay, cancellationToken);

        BillingSubscription subscription;
        lock (_sync)
        {
            var customer = _customers.FirstOrDefault(c => c.Reference == customerReference)
                ?? throw new BillingRejectedException(new[] { "Customer: not found." });
            subscription = NewSubscription((_nextId++).ToString(), planHandle, SubscriptionStates.Active, DateTimeOffset.UtcNow);
            _subscriptions.Add((customer.Id, subscription));
        }

        AfterCreateSubscription?.Invoke(subscription);
        return subscription;
    }

    public int CountCalls(string name) => Calls.Count(c => c == name);

    private BillingSubscription NewSubscription(string id, string planHandle, string state, DateTimeOffset createdAt)
    {
        var plan = Plans.FirstOrDefault(p => p.Handle == planHandle);
        return new BillingSubscription(id, state, planHandle, plan?.Name, plan?.PriceInCents, 1, "month", "USD",
            NextBillingAt: createdAt.AddMonths(1), CurrentPeriodStartedAt: createdAt, CurrentPeriodEndsAt: createdAt.AddMonths(1),
            ActivatedAt: createdAt, CreatedAt: createdAt, CanceledAt: null);
    }
}

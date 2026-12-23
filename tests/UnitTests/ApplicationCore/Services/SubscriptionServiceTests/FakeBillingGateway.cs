using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

/// <summary>
/// An in-memory billing system that behaves like Maxio where it matters to the subscribe flow: customer
/// references are unique, and a uniqueness token is consumed by every submission - successful or not.
/// </summary>
internal sealed class FakeBillingGateway : ISubscriptionBillingGateway
{
    private readonly object _sync = new();
    private long _nextId = 1000;

    public List<SubscriptionPlan> Plans { get; } = new()
    {
        Plan(1, "pro", 29900),
        Plan(2, "basic", 2900),
        Plan(3, "card-only", 999, requiresPaymentMethod: true)
    };

    public List<BillingCustomer> Customers { get; } = new();
    public List<PlanSubscription> Subscriptions { get; } = new();
    public List<NewBillingCustomer> CreateCustomerCalls { get; } = new();
    public List<(long CustomerId, string PlanHandle, string Token)> CreateSubscriptionCalls { get; } = new();
    public HashSet<string> ConsumedTokens { get; } = new();

    /// <summary>Runs before a customer is stored; throw to simulate a failure.</summary>
    public Action<NewBillingCustomer>? BeforeCreateCustomer { get; set; }

    /// <summary>Runs after the token is consumed but before a subscription is stored; throw to simulate a failure.</summary>
    public Action? BeforeCreateSubscription { get; set; }

    /// <summary>Runs after a subscription is stored; throw to simulate a response that never arrived.</summary>
    public Action? AfterCreateSubscription { get; set; }

    /// <summary>State given to newly created subscriptions.</summary>
    public string NewSubscriptionState { get; set; } = "active";

    public TimeSpan CreateSubscriptionDelay { get; set; } = TimeSpan.Zero;

    public static SubscriptionPlan Plan(long id, string handle, long priceInCents, bool requiresPaymentMethod = false) => new()
    {
        Id = id,
        Handle = handle,
        Name = handle,
        PriceInCents = priceInCents,
        Interval = 1,
        IntervalUnit = "month",
        RequiresPaymentMethod = requiresPaymentMethod
    };

    public BillingCustomer AddCustomer(string reference)
    {
        lock (_sync)
        {
            var customer = new BillingCustomer { Id = _nextId++, Reference = reference, Email = "someone@example.com" };
            Customers.Add(customer);
            return customer;
        }
    }

    public PlanSubscription AddSubscription(long customerId, string planHandle, string state = "active", DateTimeOffset? createdAt = null)
    {
        lock (_sync)
        {
            var plan = Plans.Single(p => p.Handle == planHandle);
            var subscription = new PlanSubscription
            {
                Id = _nextId++,
                State = state,
                CustomerId = customerId,
                PlanId = plan.Id,
                PlanHandle = plan.Handle,
                PlanName = plan.Name,
                PriceInCents = plan.PriceInCents,
                Currency = "USD",
                CreatedAt = createdAt ?? DateTimeOffset.UtcNow,
                NextBillingAt = DateTimeOffset.UtcNow.AddMonths(1)
            };
            Subscriptions.Add(subscription);
            return subscription;
        }
    }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<SubscriptionPlan>>(Plans.ToList());

    public Task<BillingCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            return Task.FromResult(Customers.FirstOrDefault(c => c.Reference == reference));
        }
    }

    public Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            CreateCustomerCalls.Add(customer);
            BeforeCreateCustomer?.Invoke(customer);
            if (Customers.Any(c => c.Reference == customer.Reference))
            {
                throw new BillingException(BillingErrorKind.Rejected, "Reference: must be unique - that value has been taken.");
            }

            return Task.FromResult(AddCustomer(customer.Reference));
        }
    }

    public Task<IReadOnlyList<PlanSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            return Task.FromResult<IReadOnlyList<PlanSubscription>>(Subscriptions.Where(s => s.CustomerId == customerId).ToList());
        }
    }

    public async Task<PlanSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string uniquenessToken,
        CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            CreateSubscriptionCalls.Add((customerId, planHandle, uniquenessToken));
            if (!ConsumedTokens.Add(uniquenessToken))
            {
                throw new BillingException(BillingErrorKind.DuplicateSubmission, "DuplicatePrevention::DuplicateSubmissionError");
            }
        }

        if (CreateSubscriptionDelay > TimeSpan.Zero)
        {
            await Task.Delay(CreateSubscriptionDelay, cancellationToken);
        }

        BeforeCreateSubscription?.Invoke();
        var subscription = AddSubscription(customerId, planHandle, NewSubscriptionState);
        AfterCreateSubscription?.Invoke();
        return subscription;
    }
}

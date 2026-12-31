using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.UnitTests.Builders;

/// <summary>
/// An in-memory billing system that enforces the same uniqueness rules as Maxio: one customer per
/// reference, and one subscription per reference even after it has ended.
/// </summary>
public class FakeBillingGateway : IBillingGateway
{
    private readonly object _sync = new();
    private long _nextId = 1;

    public List<SubscriptionPlan> Plans { get; } = new()
    {
        new("pro", "Pro", null, 29900, "USD", 1, "month", false),
        new("basic", "Basic", null, 2900, "USD", 1, "month", false),
        new("card-only", "Card only", null, 1000, "USD", 1, "month", true)
    };

    public List<(BillingCustomer Customer, Subscriber Details)> Customers { get; } = new();
    public List<CustomerSubscription> Subscriptions { get; } = new();

    /// <summary>Runs inside the next subscription create, before it is applied.</summary>
    public Action<long, string, string>? BeforeCreateSubscription { get; set; }

    /// <summary>Makes the next subscription create succeed but report that the response was lost.</summary>
    public bool LoseNextCreateResponse { get; set; }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<SubscriptionPlan>>(Plans);

    public async Task<BillingCustomer?> FindCustomerByReferenceAsync(string reference,
        CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        lock (_sync)
        {
            return Customers.Select(c => c.Customer).SingleOrDefault(c => c.Reference == reference);
        }
    }

    public async Task<BillingCustomer> CreateCustomerAsync(Subscriber subscriber,
        CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        lock (_sync)
        {
            if (Customers.Any(c => c.Customer.Reference == subscriber.CustomerReference))
            {
                throw new BillingRequestRejectedException(new[] { "Reference: must be unique." });
            }

            var customer = new BillingCustomer(_nextId++, subscriber.CustomerReference);
            Customers.Add((customer, subscriber));
            return customer;
        }
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        lock (_sync)
        {
            return Subscriptions.Where(s => s.CustomerId == customerId).ToList();
        }
    }

    public async Task<CustomerSubscription?> FindSubscriptionByReferenceAsync(string reference,
        CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        lock (_sync)
        {
            return Subscriptions.SingleOrDefault(s => s.Reference == reference);
        }
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle,
        string reference, CancellationToken cancellationToken = default)
    {
        await Task.Yield();

        var hook = BeforeCreateSubscription;
        BeforeCreateSubscription = null;
        hook?.Invoke(customerId, planHandle, reference);

        lock (_sync)
        {
            if (Subscriptions.Any(s => s.Reference == reference))
            {
                throw new BillingRequestRejectedException(new[] { "Reference: must be unique." });
            }

            var created = Add(customerId, planHandle, reference);
            if (LoseNextCreateResponse)
            {
                LoseNextCreateResponse = false;
                throw new BillingUnavailableException();
            }

            return created;
        }
    }

    public CustomerSubscription Add(long customerId, string planHandle, string reference, string state = "active")
    {
        var plan = Plans.Single(p => p.Handle == planHandle);
        var subscription = new CustomerSubscription
        {
            Id = _nextId++,
            CustomerId = customerId,
            State = state,
            Reference = reference,
            PlanHandle = plan.Handle,
            PlanName = plan.Name,
            PriceInCents = plan.PriceInCents,
            Currency = plan.Currency,
            Interval = plan.Interval,
            IntervalUnit = plan.IntervalUnit,
            PaymentCollectionMethod = "remittance",
            NextAssessmentAt = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
            CreatedAt = DateTimeOffset.UtcNow
        };
        Subscriptions.Add(subscription);
        return subscription;
    }

    public void SetState(long subscriptionId, string state)
    {
        var index = Subscriptions.FindIndex(s => s.Id == subscriptionId);
        Subscriptions[index] = Subscriptions[index] with { State = state };
    }
}

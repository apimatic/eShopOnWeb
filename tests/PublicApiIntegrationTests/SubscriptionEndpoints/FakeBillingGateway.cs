using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// An in-memory billing system that, like the real one, accepts each reference only once.
/// </summary>
public class FakeBillingGateway : IBillingGateway
{
    private readonly object _lock = new();
    private readonly List<(long CustomerId, BillingSubscription Subscription)> _subscriptions = new();
    private long _lastId;

    public Dictionary<string, long> Customers { get; } = new();
    public int SubscriptionCount => _subscriptions.Count;
    public BillingException? Failure { get; set; }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        await SimulateNetworkAsync();
        return new[] { new SubscriptionPlan("pro", "Pro Plan", null, 299m, "USD", 1, "month", false) };
    }

    public async Task<long?> FindCustomerAsync(string customerReference, CancellationToken cancellationToken)
    {
        await SimulateNetworkAsync();
        lock (_lock)
        {
            return Customers.TryGetValue(customerReference, out var id) ? id : null;
        }
    }

    public async Task<long> CreateCustomerAsync(string customerReference, Shopper shopper, CancellationToken cancellationToken)
    {
        await SimulateNetworkAsync();
        lock (_lock)
        {
            return Customers.TryAdd(customerReference, ++_lastId) ? _lastId : throw new BillingRejectedException("Reference taken.");
        }
    }

    public async Task<IReadOnlyList<BillingSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        await SimulateNetworkAsync();
        lock (_lock)
        {
            return _subscriptions.Where(s => s.CustomerId == customerId).Select(s => s.Subscription).ToList();
        }
    }

    public async Task<BillingSubscription?> FindSubscriptionAsync(string subscriptionReference, CancellationToken cancellationToken)
    {
        await SimulateNetworkAsync();
        lock (_lock)
        {
            return _subscriptions.Select(s => s.Subscription).SingleOrDefault(s => s.Reference == subscriptionReference);
        }
    }

    public async Task<BillingSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string subscriptionReference, CancellationToken cancellationToken)
    {
        await SimulateNetworkAsync();
        lock (_lock)
        {
            if (_subscriptions.Any(s => s.Subscription.Reference == subscriptionReference))
            {
                throw new BillingRejectedException("Reference taken.");
            }

            var subscription = new BillingSubscription
            {
                Id = ++_lastId,
                Reference = subscriptionReference,
                State = "active",
                PlanHandle = planHandle,
                PlanName = "Pro Plan",
                Price = 299m,
                Currency = "USD",
                Interval = 1,
                IntervalUnit = "month",
                NextAssessmentAt = DateTimeOffset.UtcNow.AddMonths(1),
                CreatedAt = DateTimeOffset.UtcNow
            };
            _subscriptions.Add((customerId, subscription));
            return subscription;
        }
    }

    private async Task SimulateNetworkAsync()
    {
        await Task.Delay(10);
        if (Failure is not null)
        {
            throw Failure;
        }
    }
}

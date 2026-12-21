using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// In-memory <see cref="ISubscriptionBillingClient"/> fake that mimics the semantics of
/// the Maxio-backed implementation: reference-keyed idempotency for customers and
/// subscriptions. Used to test the subscription endpoints without calling Maxio.
/// </summary>
public class FakeSubscriptionBillingClient : ISubscriptionBillingClient
{
    private readonly Dictionary<string, BillingCustomerInfo> _customersByReference = new();
    private readonly Dictionary<string, BillingSubscriptionInfo> _subscriptionsByReference = new();
    private readonly List<(BillingSubscriptionInfo Subscription, long CustomerId)> _subscriptionsByCustomer = new();

    private long _nextCustomerId = 1000;
    private long _nextSubscriptionId = 5000;

    public FakeSubscriptionBillingClient(params BillingPlanInfo[] plans)
    {
        Plans = new List<BillingPlanInfo>(plans);
    }

    public List<BillingPlanInfo> Plans { get; }

    public int EnsureCustomerCallCount { get; private set; }

    public int CreateSubscriptionCallCount { get; private set; }

    public int CustomerCount => _customersByReference.Count;

    public int SubscriptionCount => _subscriptionsByReference.Count;

    public Task<IReadOnlyList<BillingPlanInfo>> ListPlansAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<BillingPlanInfo>>(Plans);

    public Task<BillingCustomerInfo?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default)
        => Task.FromResult(_customersByReference.TryGetValue(reference, out var customer) ? customer : null);

    public Task<BillingCustomerInfo> EnsureCustomerAsync(BillingCustomerSeed customer, CancellationToken cancellationToken = default)
    {
        EnsureCustomerCallCount++;
        if (_customersByReference.TryGetValue(customer.Reference, out var existing))
        {
            return Task.FromResult(existing);
        }

        var created = new BillingCustomerInfo(
            Id: Interlocked.Increment(ref _nextCustomerId),
            Reference: customer.Reference,
            Email: customer.Email,
            FirstName: customer.FirstName,
            LastName: customer.LastName,
            Organization: customer.Organization);
        _customersByReference[customer.Reference] = created;
        return Task.FromResult(created);
    }

    public Task<BillingSubscriptionInfo?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default)
        => Task.FromResult(_subscriptionsByReference.TryGetValue(reference, out var subscription) ? subscription : null);

    public Task<IReadOnlyList<BillingSubscriptionInfo>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<BillingSubscriptionInfo>>(
            _subscriptionsByCustomer.Where(entry => entry.CustomerId == customerId)
                .Select(entry => entry.Subscription)
                .ToList());

    public Task<BillingSubscriptionInfo> CreateSubscriptionAsync(BillingSubscriptionRequest request, CancellationToken cancellationToken = default)
    {
        CreateSubscriptionCallCount++;

        // Mirrors the real client: a duplicate reference converges on the existing subscription.
        if (_subscriptionsByReference.TryGetValue(request.SubscriptionReference, out var existing))
        {
            return Task.FromResult(existing);
        }

        if (!_customersByReference.TryGetValue(request.CustomerReference, out var customer))
        {
            throw new InvalidOperationException($"Customer with reference '{request.CustomerReference}' does not exist.");
        }

        var plan = Plans.FirstOrDefault(p => string.Equals(p.Handle, request.PlanHandle, StringComparison.OrdinalIgnoreCase));
        var now = DateTimeOffset.UtcNow;
        var subscription = new BillingSubscriptionInfo(
            Id: Interlocked.Increment(ref _nextSubscriptionId),
            State: "active",
            Reference: request.SubscriptionReference,
            PlanHandle: plan?.Handle ?? request.PlanHandle,
            PlanName: plan?.Name,
            PlanPriceInCents: plan?.PriceInCents,
            PlanInterval: plan?.Interval,
            PlanIntervalUnit: plan?.IntervalUnit,
            CurrentPeriodStartedAt: now,
            CurrentPeriodEndsAt: now.AddMonths(1),
            ActivatedAt: now,
            CreatedAt: now,
            CanceledAt: null,
            CancelAtEndOfPeriod: false,
            PaymentCollectionMethod: "remittance");

        _subscriptionsByReference[subscription.Reference!] = subscription;
        _subscriptionsByCustomer.Add((subscription, customer.Id));
        return Task.FromResult(subscription);
    }
}
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>In-memory stand-in for Maxio, so these tests need no network or credentials.</summary>
internal class FakeBillingGateway : IBillingGateway
{
    private readonly Dictionary<string, BillingCustomer> _customers = new();
    private readonly List<CustomerSubscription> _subscriptions = new();

    public BillingException? Failure { get; set; }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        if (Failure is not null) throw Failure;
        return Task.FromResult<IReadOnlyList<SubscriptionPlan>>(new[]
        {
            new SubscriptionPlan("pro", "Pro", null, 29900, 1, "month", false)
        });
    }

    public Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken) =>
        Task.FromResult(_customers.GetValueOrDefault(reference));

    public Task<BillingCustomer> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken) =>
        Task.FromResult(_customers[subscriber.Reference] = new BillingCustomer(_customers.Count + 1, subscriber.Reference));

    public Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(int customerId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<CustomerSubscription>>(_subscriptions.Where(s => s.CustomerId == customerId).ToList());

    public Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken) =>
        Task.FromResult(_subscriptions.FirstOrDefault(s => s.Reference == reference));

    public Task<CustomerSubscription> CreateSubscriptionAsync(int customerId, SubscriptionPlan plan, string reference,
        CancellationToken cancellationToken)
    {
        var next = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var subscription = new CustomerSubscription(_subscriptions.Count + 1, customerId, reference, "active",
            plan.Handle, plan.Name, plan.PriceInCents, "USD", 1, "month", next, next, DateTimeOffset.UtcNow);
        _subscriptions.Add(subscription);
        return Task.FromResult(subscription);
    }
}

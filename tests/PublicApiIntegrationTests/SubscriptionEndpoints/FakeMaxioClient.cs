using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.eShopWeb.PublicApi.Subscriptions.Maxio;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// In-memory Maxio stand-in so subscription endpoint tests never need network
/// access or credentials.
/// </summary>
public sealed class FakeMaxioClient : IMaxioClient
{
    private readonly Dictionary<string, MaxioCustomer> _customers = new();
    private readonly Dictionary<string, MaxioSubscription> _subscriptions = new();
    private long _nextCustomerId = 1;
    private long _nextSubscriptionId = 1;

    public int CustomerCreations { get; private set; }

    public int SubscriptionCreations { get; private set; }

    /// <summary>
    /// Simulates a concurrent request that won the race: Maxio persists the
    /// subscription but rejects this caller with the unique-reference error.
    /// </summary>
    public bool RejectNextCreateAsDuplicate { get; set; }

    public Task<IReadOnlyList<MaxioProduct>> ListProductsInFamilyAsync(string familyHandle, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<MaxioProduct>>(Products.Where(p => p.ProductFamily?.Handle == familyHandle).ToList());

    public Task<MaxioProduct?> GetProductByHandleAsync(string handle, CancellationToken cancellationToken = default) =>
        Task.FromResult(Products.FirstOrDefault(p => p.Handle == handle));

    public Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default) =>
        Task.FromResult(_customers.TryGetValue(reference, out var customer) ? customer : null);

    public Task<MaxioCustomer> CreateCustomerAsync(MaxioNewCustomer customer, CancellationToken cancellationToken = default)
    {
        CustomerCreations++;
        var created = new MaxioCustomer
        {
            Id = _nextCustomerId++,
            Reference = customer.Reference,
            Email = customer.Email,
            FirstName = customer.FirstName,
            LastName = customer.LastName
        };
        _customers[customer.Reference] = created;
        return Task.FromResult(created);
    }

    public Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default) =>
        Task.FromResult(_subscriptions.TryGetValue(reference, out var subscription) ? subscription : null);

    public Task<MaxioSubscription> CreateSubscriptionAsync(MaxioNewSubscription subscription, CancellationToken cancellationToken = default)
    {
        SubscriptionCreations++;
        var product = Products.First(p => p.Handle == subscription.ProductHandle);
        var customer = _customers[subscription.CustomerReference];
        var created = new MaxioSubscription
        {
            Id = _nextSubscriptionId++,
            Reference = subscription.Reference,
            State = "active",
            ProductPriceInCents = product.PriceInCents,
            CurrentBillingAmountInCents = product.PriceInCents,
            CurrentPeriodEndsAt = DateTimeOffset.UtcNow.AddMonths(1),
            ActivatedAt = DateTimeOffset.UtcNow,
            Product = product,
            Customer = customer
        };
        _subscriptions[subscription.Reference] = created;
        if (RejectNextCreateAsDuplicate)
        {
            RejectNextCreateAsDuplicate = false;
            throw new MaxioApiException(
                HttpStatusCode.UnprocessableEntity,
                "Maxio API request failed: Reference: must be unique - that value has been taken.",
                new[] { "Reference: must be unique - that value has been taken." });
        }

        return Task.FromResult(created);
    }

    public Task<MaxioSubscription?> GetSubscriptionAsync(long subscriptionId, CancellationToken cancellationToken = default) =>
        Task.FromResult(_subscriptions.Values.FirstOrDefault(s => s.Id == subscriptionId));

    public Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<MaxioSubscription>>(_subscriptions.Values.Where(s => s.Customer?.Id == customerId).ToList());

    private static readonly List<MaxioProduct> Products = new()
    {
        new MaxioProduct
        {
            Id = 1,
            Handle = "pro-plan",
            Name = "Pro Plan",
            PriceInCents = 29900,
            Interval = 1,
            IntervalUnit = "month",
            ProductFamily = new MaxioProductFamily { Handle = "test-family" }
        },
        new MaxioProduct
        {
            Id = 2,
            Handle = "basic-plan",
            Name = "Basic Plan",
            PriceInCents = 2900,
            Interval = 1,
            IntervalUnit = "month",
            ProductFamily = new MaxioProductFamily { Handle = "test-family" }
        }
    };
}

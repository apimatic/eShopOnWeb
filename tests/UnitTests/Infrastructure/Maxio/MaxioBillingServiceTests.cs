using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Maxio;

public class MaxioBillingServiceTests
{
    private const string FamilyHandle = "eshop-subscribe";

    [Fact]
    public async Task GetAvailablePlans_FiltersArchivedAndCardRequiredProducts_AndSortsByPrice()
    {
        var client = new FakeMaxioClient();
        client.Products.Add(NewProduct("pro", "Pro Plan", 29900));
        client.Products.Add(NewProduct("basic", "Basic Plan", 2900));
        client.Products.Add(NewProduct("archived", "Archived Plan", 100, archived: true));
        client.Products.Add(NewProduct("card-required", "Card Plan", 5000, requiresCard: true));

        var service = NewService(client);

        var plans = await service.GetAvailablePlansAsync();

        Assert.Equal(new[] { "basic", "pro" }, plans.Select(p => p.Handle).ToArray());
        Assert.Equal(29m, plans[0].Price);
        Assert.False(plans[1].RequiresPaymentMethod);
    }

    [Fact]
    public async Task Subscribe_CreatesCustomerAndSubscription_OnFirstCall()
    {
        var client = new FakeMaxioClient();
        client.Products.Add(NewProduct("pro", "Pro Plan", 29900));
        var service = NewService(client);
        var subscriber = NewSubscriber("user-1");

        var result = await service.SubscribeAsync(subscriber, "pro");

        Assert.False(result.AlreadyExisted);
        Assert.True(result.CustomerCreated);
        Assert.Equal("pro", result.Subscription.PlanHandle);
        Assert.Equal(29900, result.Subscription.PriceInCents);
        Assert.Equal(299m, result.Subscription.Price);
        Assert.Equal("active", result.Subscription.State);
        Assert.NotNull(result.Subscription.NextBillingDate);
        Assert.Equal(1, client.CreateCustomerCalls);
        Assert.Equal(1, client.CreateSubscriptionCalls);
        Assert.Equal(subscriber.CustomerReference, client.Customers.Single().Value.Reference);
    }

    [Fact]
    public async Task Subscribe_IsIdempotent_ForRepeatedRequests()
    {
        var client = new FakeMaxioClient();
        client.Products.Add(NewProduct("pro", "Pro Plan", 29900));
        var service = NewService(client);
        var subscriber = NewSubscriber("user-1");

        var first = await service.SubscribeAsync(subscriber, "pro");
        var second = await service.SubscribeAsync(subscriber, "pro");

        Assert.False(first.AlreadyExisted);
        Assert.True(second.AlreadyExisted);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
        Assert.Equal(1, client.CreateCustomerCalls);
        Assert.Equal(1, client.CreateSubscriptionCalls);
    }

    [Fact]
    public async Task Subscribe_WithoutPlanHandle_UsesHighestPricedPlan()
    {
        var client = new FakeMaxioClient();
        client.Products.Add(NewProduct("basic", "Basic Plan", 2900));
        client.Products.Add(NewProduct("pro", "Pro Plan", 29900));
        var service = NewService(client);

        var result = await service.SubscribeAsync(NewSubscriber("user-1"), planHandle: null);

        Assert.Equal("pro", result.Subscription.PlanHandle);
    }

    [Fact]
    public async Task Subscribe_WithUnknownPlan_ThrowsPlanNotFound()
    {
        var client = new FakeMaxioClient();
        client.Products.Add(NewProduct("pro", "Pro Plan", 29900));
        var service = NewService(client);

        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(
            () => service.SubscribeAsync(NewSubscriber("user-1"), "does-not-exist"));
    }

    [Fact]
    public async Task Subscribe_ConcurrentRequests_CreateSingleCustomerAndSubscription()
    {
        var client = new FakeMaxioClient();
        client.Products.Add(NewProduct("pro", "Pro Plan", 29900));
        var service = NewService(client);
        var subscriber = NewSubscriber("concurrent-user");

        var results = await Task.WhenAll(
            Enumerable.Range(0, 10).Select(_ => service.SubscribeAsync(subscriber, "pro")));

        Assert.Single(results.Select(r => r.Subscription.Id).Distinct());
        Assert.Equal(1, client.CreateCustomerCalls);
        Assert.Equal(1, client.CreateSubscriptionCalls);
        Assert.Equal(1, results.Count(r => !r.AlreadyExisted));
    }

    [Fact]
    public async Task GetSubscriptions_ReturnsEmpty_WhenCustomerDoesNotExist()
    {
        var service = NewService(new FakeMaxioClient());

        var subscriptions = await service.GetSubscriptionsAsync("unknown-user");

        Assert.Empty(subscriptions);
    }

    private static MaxioBillingService NewService(FakeMaxioClient client)
    {
        var options = Options.Create(new MaxioOptions
        {
            ApiKey = "test-key",
            Subdomain = "test-site",
            ProductFamilyHandle = FamilyHandle
        });

        return new MaxioBillingService(client, options, NullLogger<MaxioBillingService>.Instance);
    }

    private static SubscriberIdentity NewSubscriber(string userId) =>
        SubscriberIdentity.Create(userId, $"{userId}@example.com", userId);

    private static MaxioProduct NewProduct(
        string handle,
        string name,
        long priceInCents,
        bool archived = false,
        bool requiresCard = false) => new()
    {
        Id = Math.Abs(handle.GetHashCode()),
        Handle = handle,
        Name = name,
        PriceInCents = priceInCents,
        Interval = 1,
        IntervalUnit = "month",
        RequireCreditCard = requiresCard,
        ArchivedAt = archived ? DateTimeOffset.UtcNow : null,
        ProductFamily = new MaxioProductFamily { Id = 1, Handle = FamilyHandle, Name = "Family" }
    };

    private sealed class FakeMaxioClient : IMaxioClient
    {
        private readonly object _sync = new();
        private int _nextCustomerId = 1;
        private int _nextSubscriptionId = 100;

        public List<MaxioProductFamily> Families { get; } = new()
        {
            new MaxioProductFamily { Id = 1, Handle = FamilyHandle, Name = "Family" }
        };

        public List<MaxioProduct> Products { get; } = new();

        public Dictionary<string, MaxioCustomer> Customers { get; } = new();

        public List<MaxioSubscription> Subscriptions { get; } = new();

        public MaxioSite Site { get; } = new()
        {
            Id = 1,
            Subdomain = "test-site",
            RelationshipInvoicingEnabled = true
        };

        public int CreateCustomerCalls { get; private set; }
        public int CreateSubscriptionCalls { get; private set; }

        public Task<IReadOnlyList<MaxioProductFamily>> GetProductFamiliesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<MaxioProductFamily>>(Families);

        public Task<IReadOnlyList<MaxioProduct>> GetProductsForFamilyAsync(int productFamilyId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<MaxioProduct>>(Products);

        public Task<MaxioCustomer?> GetCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
        {
            lock (_sync)
            {
                Customers.TryGetValue(reference, out var customer);
                return Task.FromResult(customer);
            }
        }

        public Task<MaxioCustomer> CreateCustomerAsync(MaxioNewCustomer customer, CancellationToken cancellationToken = default)
        {
            lock (_sync)
            {
                CreateCustomerCalls++;
                if (Customers.ContainsKey(customer.Reference))
                {
                    throw new MaxioApiException(HttpStatusCode.UnprocessableEntity, "duplicate reference");
                }

                var created = new MaxioCustomer
                {
                    Id = _nextCustomerId++,
                    Reference = customer.Reference,
                    FirstName = customer.FirstName,
                    LastName = customer.LastName,
                    Email = customer.Email
                };
                Customers[customer.Reference] = created;
                return Task.FromResult(created);
            }
        }

        public Task<MaxioSubscription?> GetSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default)
        {
            lock (_sync)
            {
                return Task.FromResult(Subscriptions.FirstOrDefault(s => s.Reference == reference));
            }
        }

        public Task<MaxioSubscription> CreateSubscriptionAsync(MaxioNewSubscription subscription, CancellationToken cancellationToken = default)
        {
            lock (_sync)
            {
                CreateSubscriptionCalls++;
                var now = DateTimeOffset.UtcNow;
                var created = new MaxioSubscription
                {
                    Id = _nextSubscriptionId++,
                    Reference = subscription.Reference,
                    State = "active",
                    Product = Products.First(p => p.Handle == subscription.ProductHandle),
                    Customer = Customers.Values.First(c => c.Id == subscription.CustomerId),
                    ProductPriceInCents = Products.First(p => p.Handle == subscription.ProductHandle).PriceInCents,
                    CreatedAt = now,
                    ActivatedAt = now,
                    CurrentPeriodStartedAt = now,
                    CurrentPeriodEndsAt = now.AddMonths(1),
                    NextAssessmentAt = now.AddMonths(1)
                };
                Subscriptions.Add(created);
                return Task.FromResult(created);
            }
        }

        public Task<IReadOnlyList<MaxioSubscription>> GetCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken = default)
        {
            lock (_sync)
            {
                return Task.FromResult<IReadOnlyList<MaxioSubscription>>(
                    Subscriptions.Where(s => s.Customer?.Id == customerId).ToList());
            }
        }

        public Task<MaxioSite?> GetSiteAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<MaxioSite?>(Site);
    }
}
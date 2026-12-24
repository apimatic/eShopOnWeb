using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure;

public class MaxioBillingServiceTests
{
    private static readonly MaxioSite Site = new MaxioSite
    {
        Id = 1,
        Currency = "USD",
        RelationshipInvoicingEnabled = true
    };

    [Fact]
    public async Task GetPlansAsync_MarksHighestPricedCardlessPlanAsDefault()
    {
        var client = Substitute.For<IMaxioClient>();
        client.GetSiteAsync(Arg.Any<CancellationToken>()).Returns(Site);
        client.GetProductsAsync("eshop-subscribe", Arg.Any<CancellationToken>()).Returns(new List<MaxioProduct>
        {
            Product("basic-plan", "Basic Plan", 2900),
            Product("eshop-pro", "Pro Plan", 29900),
            Product("enterprise", "Enterprise", 99900, requiresCard: true),
            Product("archived", "Archived", 100, archived: true)
        });

        var service = CreateService(client);
        var plans = await service.GetPlansAsync(CancellationToken.None);

        Assert.Equal(3, plans.Count);
        Assert.DoesNotContain(plans, plan => plan.Handle == "archived");
        Assert.Equal("eshop-pro", plans.Single(plan => plan.IsDefault).Handle);
        Assert.True(plans.Single(plan => plan.Handle == "enterprise").RequiresPaymentMethod);
    }

    [Fact]
    public async Task SubscribeAsync_CreatesCustomerAndSubscription_WhenNoneExist()
    {
        var client = Substitute.For<IMaxioClient>();
        client.GetSiteAsync(Arg.Any<CancellationToken>()).Returns(Site);
        client.GetProductsAsync("eshop-subscribe", Arg.Any<CancellationToken>())
            .Returns(new List<MaxioProduct> { Product("eshop-pro", "Pro Plan", 29900) });
        client.FindCustomerByReferenceAsync("eshop-user-user-1", Arg.Any<CancellationToken>())
            .Returns((MaxioCustomer?)null);
        client.CreateCustomerAsync(Arg.Any<MaxioCustomerInput>(), Arg.Any<CancellationToken>())
            .Returns(new MaxioCustomer { Id = 42, Reference = "eshop-user-user-1", Email = "shopper@example.com" });
        client.GetCustomerSubscriptionsAsync(42, Arg.Any<CancellationToken>())
            .Returns(new List<MaxioSubscription>());
        client.CreateSubscriptionAsync(Arg.Any<MaxioSubscriptionInput>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var input = call.Arg<MaxioSubscriptionInput>();
                return new MaxioSubscription
                {
                    Id = 100,
                    State = "active",
                    Reference = input.Reference,
                    Currency = "USD",
                    ProductPriceInCents = 29900,
                    CurrentPeriodEndsAt = new DateTimeOffset(2027, 1, 24, 0, 0, 0, TimeSpan.Zero),
                    Product = new MaxioProduct { Handle = "eshop-pro", Name = "Pro Plan", PriceInCents = 29900, Interval = 1, IntervalUnit = "month" }
                };
            });

        var service = CreateService(client);
        var result = await service.SubscribeAsync(Customer("user-1"), "eshop-pro", CancellationToken.None);

        Assert.False(result.AlreadySubscribed);
        Assert.Equal("active", result.Subscription.State);
        Assert.Equal("eshop-pro", result.Subscription.PlanHandle);
        Assert.Equal(29900, result.Subscription.PriceInCents);
        Assert.Equal(new DateTimeOffset(2027, 1, 24, 0, 0, 0, TimeSpan.Zero), result.Subscription.NextBillingAt);
        await client.Received(1).CreateCustomerAsync(Arg.Is<MaxioCustomerInput>(input => input.Reference == "eshop-user-user-1"), Arg.Any<CancellationToken>());
        await client.Received(1).CreateSubscriptionAsync(Arg.Is<MaxioSubscriptionInput>(input => input.ProductHandle == "eshop-pro" && input.PaymentCollectionMethod == "remittance"), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SubscribeAsync_ReturnsExistingSubscription_WithoutCreatingDuplicate()
    {
        var client = Substitute.For<IMaxioClient>();
        client.GetSiteAsync(Arg.Any<CancellationToken>()).Returns(Site);
        client.GetProductsAsync("eshop-subscribe", Arg.Any<CancellationToken>())
            .Returns(new List<MaxioProduct> { Product("eshop-pro", "Pro Plan", 29900) });
        client.FindCustomerByReferenceAsync("eshop-user-user-1", Arg.Any<CancellationToken>())
            .Returns(new MaxioCustomer { Id = 42, Reference = "eshop-user-user-1" });
        client.GetCustomerSubscriptionsAsync(42, Arg.Any<CancellationToken>())
            .Returns(new List<MaxioSubscription>
            {
                new MaxioSubscription
                {
                    Id = 100,
                    State = "active",
                    Reference = "eshop-sub-user-1-eshop-pro",
                    Product = new MaxioProduct { Handle = "eshop-pro", Name = "Pro Plan" }
                }
            });

        var service = CreateService(client);
        var result = await service.SubscribeAsync(Customer("user-1"), "eshop-pro", CancellationToken.None);

        Assert.True(result.AlreadySubscribed);
        Assert.Equal(100, result.Subscription.Id);
        await client.DidNotReceive().CreateSubscriptionAsync(Arg.Any<MaxioSubscriptionInput>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SubscribeAsync_ConcurrentCalls_CreateOnlyOneSubscription()
    {
        var client = new StatefulMaxioClient();
        var service = CreateService(client);
        var customer = Customer("concurrent-user");

        var results = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() => service.SubscribeAsync(customer, "eshop-pro", CancellationToken.None))));

        Assert.Equal(1, client.CreateSubscriptionCalls);
        Assert.Single(client.Subscriptions);
        Assert.All(results, result => Assert.Equal(client.Subscriptions[0].Id, result.Subscription.Id));
        Assert.Equal(1, results.Count(result => !result.AlreadySubscribed));
    }

    [Fact]
    public async Task SubscribeAsync_RejectsPlanRequiringPaymentMethod()
    {
        var client = Substitute.For<IMaxioClient>();
        client.GetSiteAsync(Arg.Any<CancellationToken>()).Returns(Site);
        client.GetProductsAsync("eshop-subscribe", Arg.Any<CancellationToken>())
            .Returns(new List<MaxioProduct> { Product("enterprise", "Enterprise", 99900, requiresCard: true) });

        var service = CreateService(client);

        await Assert.ThrowsAsync<MaxioPlanRequiresPaymentMethodException>(
            () => service.SubscribeAsync(Customer("user-1"), "enterprise", CancellationToken.None));
    }

    private static MaxioBillingService CreateService(IMaxioClient client)
    {
        return new MaxioBillingService(
            client,
            new MemoryCache(new MemoryCacheOptions()),
            new StripedAsyncLock(),
            Options.Create(new MaxioOptions { ProductFamilyHandle = "eshop-subscribe", ApiKey = "test", Subdomain = "test" }),
            NullLogger<MaxioBillingService>.Instance);
    }

    private static BillingCustomerInfo Customer(string userId) =>
        new BillingCustomerInfo(userId, "shopper@example.com", "shopper", "Customer");

    private static MaxioProduct Product(string handle, string name, long priceInCents, bool requiresCard = false, bool archived = false) =>
        new MaxioProduct
        {
            Id = Math.Abs(handle.GetHashCode()),
            Handle = handle,
            Name = name,
            PriceInCents = priceInCents,
            Interval = 1,
            IntervalUnit = "month",
            RequireCreditCard = requiresCard,
            ArchivedAt = archived ? DateTimeOffset.UtcNow : null,
            ProductFamily = new MaxioProductFamily { Handle = "eshop-subscribe" }
        };

    /// <summary>
    /// Minimal stateful fake used to exercise the per-user concurrency guard.
    /// </summary>
    private sealed class StatefulMaxioClient : IMaxioClient
    {
        private readonly object _sync = new object();
        private MaxioCustomer? _customer;
        private long _nextSubscriptionId = 100;

        public int CreateSubscriptionCalls { get; private set; }
        public List<MaxioSubscription> Subscriptions { get; } = new List<MaxioSubscription>();

        public Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken) => Task.FromResult(Site);

        public Task<IReadOnlyList<MaxioProduct>> GetProductsAsync(string productFamilyHandle, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<MaxioProduct>>(new List<MaxioProduct> { Product("eshop-pro", "Pro Plan", 29900) });

        public Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken) =>
            Task.FromResult(_customer);

        public Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerInput customer, CancellationToken cancellationToken)
        {
            lock (_sync)
            {
                _customer ??= new MaxioCustomer { Id = 42, Reference = customer.Reference, Email = customer.Email };
                return Task.FromResult(_customer);
            }
        }

        public Task<IReadOnlyList<MaxioSubscription>> GetCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
        {
            lock (_sync)
            {
                return Task.FromResult<IReadOnlyList<MaxioSubscription>>(Subscriptions.ToList());
            }
        }

        public Task<MaxioSubscription> CreateSubscriptionAsync(MaxioSubscriptionInput subscription, string uniquenessToken, CancellationToken cancellationToken)
        {
            lock (_sync)
            {
                CreateSubscriptionCalls++;
                var created = new MaxioSubscription
                {
                    Id = _nextSubscriptionId++,
                    State = "active",
                    Reference = subscription.Reference,
                    Currency = "USD",
                    ProductPriceInCents = 29900,
                    Product = new MaxioProduct { Handle = subscription.ProductHandle, Name = "Pro Plan", PriceInCents = 29900, Interval = 1, IntervalUnit = "month" }
                };

                Subscriptions.Add(created);
                return Task.FromResult(created);
            }
        }
    }
}
#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.eShopWeb.Infrastructure.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests.Subscriptions;

public class MaxioSubscriptionServiceTests
{
    private static readonly SubscriptionUser TestUser = new("user-1", "demo@example.com", "demo@example.com");

    [Fact]
    public async Task SubscribeCreatesCustomerAndSubscription()
    {
        var family = "family-create";
        var (service, client) = NewService(family);
        var product = Product(1, "eshop-pro", 29900);
        client.ListProductsForFamilyAsync(family, Arg.Any<CancellationToken>())
            .Returns(new[] { product, Product(2, "basic-plan", 2900) });
        client.FindCustomerByReferenceAsync(TestUser.Id, Arg.Any<CancellationToken>())
            .Returns((MaxioCustomer?)null);
        client.CreateCustomerAsync(Arg.Any<MaxioNewCustomer>(), Arg.Any<CancellationToken>())
            .Returns(new MaxioCustomer { Id = 42, Email = TestUser.Email, Reference = TestUser.Id });
        client.ListCustomerSubscriptionsAsync(42, Arg.Any<CancellationToken>())
            .Returns(new List<MaxioSubscription>());
        client.CreateSubscriptionAsync(Arg.Any<MaxioNewSubscription>(), Arg.Any<CancellationToken>())
            .Returns(Subscription(99, product, "active", "eshop-user-1-eshop-pro"));

        var result = await service.SubscribeAsync(TestUser, "eshop-pro");

        Assert.True(result.WasCreated);
        Assert.Equal(99, result.Subscription.Id);
        Assert.Equal("Pro Plan", result.Subscription.ProductName);
        await client.Received(1).CreateCustomerAsync(
            Arg.Is<MaxioNewCustomer>(c => c.Reference == TestUser.Id && c.Email == TestUser.Email),
            Arg.Any<CancellationToken>());
        await client.Received(1).CreateSubscriptionAsync(
            Arg.Is<MaxioNewSubscription>(s =>
                s.CustomerId == 42 &&
                s.ProductHandle == "eshop-pro" &&
                s.Reference == "eshop-user-1-eshop-pro" &&
                s.PaymentCollectionMethod == "remittance"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SubscribeReturnsExistingLiveSubscriptionWithoutCreatingDuplicate()
    {
        var family = "family-existing";
        var (service, client) = NewService(family);
        var product = Product(1, "eshop-pro", 29900);
        var existing = Subscription(99, product, "active", "eshop-user-1-eshop-pro");
        client.ListProductsForFamilyAsync(family, Arg.Any<CancellationToken>())
            .Returns(new[] { product });
        client.FindCustomerByReferenceAsync(TestUser.Id, Arg.Any<CancellationToken>())
            .Returns(new MaxioCustomer { Id = 42, Email = TestUser.Email, Reference = TestUser.Id });
        client.ListCustomerSubscriptionsAsync(42, Arg.Any<CancellationToken>())
            .Returns(new List<MaxioSubscription> { existing });

        var result = await service.SubscribeAsync(TestUser, "eshop-pro");

        Assert.False(result.WasCreated);
        Assert.Equal(99, result.Subscription.Id);
        await client.DidNotReceive().CreateSubscriptionAsync(
            Arg.Any<MaxioNewSubscription>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ConcurrentSubscribesCreateOnlyOneSubscription()
    {
        var family = "family-concurrent";
        var (service, client) = NewService(family);
        var product = Product(1, "eshop-pro", 29900);
        var created = Subscription(99, product, "active", "eshop-user-1-eshop-pro");
        client.ListProductsForFamilyAsync(family, Arg.Any<CancellationToken>())
            .Returns(new[] { product });
        client.FindCustomerByReferenceAsync(TestUser.Id, Arg.Any<CancellationToken>())
            .Returns(new MaxioCustomer { Id = 42, Email = TestUser.Email, Reference = TestUser.Id });
        client.ListCustomerSubscriptionsAsync(42, Arg.Any<CancellationToken>())
            .Returns(new List<MaxioSubscription>(), new List<MaxioSubscription> { created });
        client.CreateSubscriptionAsync(Arg.Any<MaxioNewSubscription>(), Arg.Any<CancellationToken>())
            .Returns(created);

        var results = await Task.WhenAll(
            service.SubscribeAsync(TestUser, "eshop-pro"),
            service.SubscribeAsync(TestUser, "eshop-pro"));

        Assert.Single(results, r => r.WasCreated);
        Assert.Single(results, r => !r.WasCreated);
        Assert.All(results, r => Assert.Equal(99, r.Subscription.Id));
        await client.Received(1).CreateSubscriptionAsync(
            Arg.Any<MaxioNewSubscription>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SubscribeWithUnknownPlanThrows()
    {
        var family = "family-unknown-plan";
        var (service, client) = NewService(family);
        client.ListProductsForFamilyAsync(family, Arg.Any<CancellationToken>())
            .Returns(new[] { Product(1, "eshop-pro", 29900) });

        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(
            () => service.SubscribeAsync(TestUser, "missing-plan"));
    }

    [Fact]
    public async Task GetCustomerSubscriptionsReturnsEmptyWhenNoCustomerExists()
    {
        var family = "family-no-customer";
        var (service, client) = NewService(family);
        client.FindCustomerByReferenceAsync("unknown", Arg.Any<CancellationToken>())
            .Returns((MaxioCustomer?)null);

        var subscriptions = await service.GetCustomerSubscriptionsAsync("unknown");

        Assert.Empty(subscriptions);
    }

    [Fact]
    public async Task GetCustomerSubscriptionsMapsPlanAndNextBillingDate()
    {
        var family = "family-my-subscriptions";
        var (service, client) = NewService(family);
        var product = Product(1, "eshop-pro", 29900);
        var periodEnds = new DateTimeOffset(2027, 1, 24, 17, 10, 23, TimeSpan.FromHours(5));
        var maxioSubscription = Subscription(99, product, "active", "ref-1");
        maxioSubscription.CurrentPeriodEndsAt = periodEnds;
        maxioSubscription.Currency = "USD";
        client.FindCustomerByReferenceAsync("user-1", Arg.Any<CancellationToken>())
            .Returns(new MaxioCustomer { Id = 42, Email = TestUser.Email, Reference = TestUser.Id });
        client.ListCustomerSubscriptionsAsync(42, Arg.Any<CancellationToken>())
            .Returns(new List<MaxioSubscription> { maxioSubscription });

        var subscriptions = await service.GetCustomerSubscriptionsAsync("user-1");

        var subscription = Assert.Single(subscriptions);
        Assert.Equal("eshop-pro", subscription.ProductHandle);
        Assert.Equal("Pro Plan", subscription.ProductName);
        Assert.Equal(29900, subscription.PriceInCents);
        Assert.Equal(periodEnds, subscription.NextBillingDate);
    }

    private static (MaxioSubscriptionService Service, IMaxioClient Client) NewService(string familyHandle)
    {
        var client = Substitute.For<IMaxioClient>();
        var options = Options.Create(new MaxioOptions
        {
            ApiKey = "test-key",
            Subdomain = "test-site",
            ProductFamilyHandle = familyHandle
        });
        var service = new MaxioSubscriptionService(
            client,
            options,
            Substitute.For<ILogger<MaxioSubscriptionService>>());
        return (service, client);
    }

    private static MaxioProduct Product(long id, string handle, long priceInCents)
    {
        return new MaxioProduct
        {
            Id = id,
            Name = "Pro Plan",
            Handle = handle,
            Description = "Pro plan",
            PriceInCents = priceInCents,
            Interval = 1,
            IntervalUnit = "month",
            RequireCreditCard = false,
            ProductFamily = new MaxioProductFamily { Id = 1, Name = "Family", Handle = "family" }
        };
    }

    private static MaxioSubscription Subscription(long id, MaxioProduct product, string state, string reference)
    {
        return new MaxioSubscription
        {
            Id = id,
            State = state,
            Reference = reference,
            ProductPriceInCents = product.PriceInCents,
            Product = product,
            CurrentPeriodStartedAt = new DateTimeOffset(2026, 12, 24, 17, 10, 23, TimeSpan.FromHours(5)),
            CurrentPeriodEndsAt = new DateTimeOffset(2027, 1, 24, 17, 10, 23, TimeSpan.FromHours(5)),
            CreatedAt = new DateTimeOffset(2026, 12, 24, 17, 10, 23, TimeSpan.FromHours(5))
        };
    }
}

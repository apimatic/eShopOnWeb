using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Subscriptions;

public class SubscriptionServiceTests
{
    private static readonly ShopperIdentity Shopper = new("user-1", "shopper@example.com", "shopper", "eShopOnWeb");
    private const string Family = "eshop-subscribe";
    private const string Plan = "eshop-pro";

    [Fact]
    public async Task SubscribeAsync_ReturnsExistingSubscriptionWhenAlreadyEnrolled()
    {
        var client = Substitute.For<IMaxioClient>();
        var existing = ExistingSubscription();
        client.ListProductsForFamilyAsync(Family, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<MaxioProduct>>(new[] { Product() }));
        client.FindCustomerByReferenceAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<MaxioCustomer?>(new MaxioCustomer { Id = 42 }));
        client.FindSubscriptionByReferenceAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<MaxioSubscription?>(existing));
        client.ReadSubscriptionAsync(existing.Id, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<MaxioSubscription?>(existing));

        var service = CreateService(client);

        var result = await service.SubscribeAsync(Shopper, Plan, CancellationToken.None);

        Assert.True(result.AlreadySubscribed);
        Assert.Equal(existing.Id, result.SubscriptionId);
        await client.DidNotReceive().CreateSubscriptionAsync(
            Arg.Any<long>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ConcurrentSubscribeAsync_CreatesOnlyOneSubscription()
    {
        var client = Substitute.For<IMaxioClient>();
        MaxioSubscription? created = null;
        var createCalls = 0;
        var subscriptionReference = SubscriptionService.SubscriptionReference(Shopper.UserId, Plan);

        client.ListProductsForFamilyAsync(Family, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<MaxioProduct>>(new[] { Product() }));
        client.ReadSiteAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new MaxioSite { RelationshipInvoicingEnabled = true }));
        client.FindCustomerByReferenceAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<MaxioCustomer?>(new MaxioCustomer { Id = 42 }));
        client.FindSubscriptionByReferenceAsync(subscriptionReference, Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(created));
        client.CreateSubscriptionAsync(Arg.Any<long>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                Interlocked.Increment(ref createCalls);
                await Task.Delay(30);
                created = ExistingSubscription();
                return created;
            });
        client.ReadSubscriptionAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(created!));

        var service = CreateService(client);

        var results = await Task.WhenAll(
            service.SubscribeAsync(Shopper, Plan, CancellationToken.None),
            service.SubscribeAsync(Shopper, Plan, CancellationToken.None));

        Assert.Equal(1, createCalls);
        Assert.Equal(2, results.Length);
        Assert.All(results, result => Assert.Equal(99, result.SubscriptionId));
        Assert.Single(results.Where(result => result.AlreadySubscribed));
        await client.Received(1).CreateSubscriptionAsync(
            42, Plan, subscriptionReference, "remittance", Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void UniquenessToken_IsStableForTheSameOperation()
    {
        var first = SubscriptionService.UniquenessToken("subscription:key");
        var second = SubscriptionService.UniquenessToken("subscription:key");

        Assert.Equal(first, second);
        Assert.True(Guid.TryParse(first, out _));
        Assert.NotEqual(first, SubscriptionService.UniquenessToken("subscription:other"));
    }

    [Theory]
    [InlineData("https://tenant.example.com/api/", "tenant.example")]
    public void ResolveBaseUrl_UsesOverrideWhenProvided(string overrideUrl, string subdomain)
    {
        var settings = ValidSettings();
        settings.BaseUrl = overrideUrl;

        Assert.Equal(overrideUrl, settings.ResolveBaseUrl());
        settings.BaseUrl = null;
        Assert.Equal($"https://{subdomain}.chargify.com", settings.ResolveBaseUrl());
    }

    private static SubscriptionService CreateService(IMaxioClient client)
    {
        return new SubscriptionService(client, Options.Create(ValidSettings()),
            new MemoryCache(new MemoryCacheOptions()), new KeyedAsyncLock(),
            NullLogger<SubscriptionService>.Instance);
    }

    private static MaxioSettings ValidSettings() => new()
    {
        ApiKey = "test-key",
        Subdomain = "tenant.example",
        ProductFamilyHandle = Family
    };

    private static MaxioProduct Product() => new()
    {
        Id = 7,
        Handle = Plan,
        Name = "Pro Plan",
        PriceInCents = 29900,
        Interval = 1,
        IntervalUnit = "month"
    };

    private static MaxioSubscription ExistingSubscription() => new()
    {
        Id = 99,
        State = "active",
        Reference = SubscriptionService.SubscriptionReference(Shopper.UserId, Plan),
        Customer = new MaxioCustomer { Id = 42 },
        Product = Product(),
        ProductPriceInCents = 29900,
        CurrentPeriodEndsAt = DateTimeOffset.UtcNow.AddMonths(1).ToString("O")
    };
}

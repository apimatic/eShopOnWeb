using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Maxio;

public class SubscriptionServiceTests
{
    private const string UserKey = "shopper@example.com";
    private const string FamilyHandle = "test-family";
    private const string PlanHandle = "pro-plan";

    private readonly IMaxioClient _client = Substitute.For<IMaxioClient>();

    [Fact]
    public async Task SubscribeAsync_CreatesCustomerAndSubscriptionWithStableReferences()
    {
        ConfigureCatalog();
        _client.LookupCustomerByReferenceAsync(CustomerReference(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<MaxioCustomer?>(null));
        _client.CreateCustomerAsync(Arg.Any<CreateCustomerPayload>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new MaxioCustomer { Id = 42, Email = UserKey }));
        _client.LookupSubscriptionByReferenceAsync(SubscriptionReference(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<MaxioSubscription?>(null));
        _client.ListCustomerSubscriptionsAsync(42, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<MaxioSubscription>>(Array.Empty<MaxioSubscription>()));
        _client.CreateSubscriptionAsync(Arg.Any<CreateSubscriptionPayload>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(ActiveSubscription()));

        var result = await CreateService().SubscribeAsync(UserKey, PlanHandle, CancellationToken.None);

        Assert.True(result.Created);
        Assert.Equal("active", result.Subscription.State);
        Assert.Equal(299m, result.Subscription.Price);
        Assert.Equal("USD", result.Subscription.Currency);
        Assert.Equal(new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero), result.Subscription.NextBillingAt);

        await _client.Received(1).CreateCustomerAsync(
            Arg.Is<CreateCustomerPayload>(c => c.Email == UserKey && c.Reference == CustomerReference()),
            Arg.Any<CancellationToken>());
        await _client.Received(1).CreateSubscriptionAsync(
            Arg.Is<CreateSubscriptionPayload>(s =>
                s.ProductHandle == PlanHandle && s.CustomerId == 42 && s.Reference == SubscriptionReference()),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SubscribeAsync_ReturnsExistingSubscriptionWithoutRecreatingAnything()
    {
        ConfigureCatalog();
        _client.LookupSubscriptionByReferenceAsync(SubscriptionReference(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<MaxioSubscription?>(ActiveSubscription()));

        var result = await CreateService().SubscribeAsync(UserKey, PlanHandle, CancellationToken.None);

        Assert.False(result.Created);
        Assert.Equal(95817932, result.Subscription.Id);
        await _client.DidNotReceiveWithAnyArgs().CreateCustomerAsync(default!, default);
        await _client.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default!, default);
    }

    [Fact]
    public async Task SubscribeAsync_DoesNotDuplicateWhenCustomerHasAnActiveSubscription()
    {
        ConfigureCatalog();
        _client.LookupSubscriptionByReferenceAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<MaxioSubscription?>(null));
        _client.LookupCustomerByReferenceAsync(CustomerReference(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<MaxioCustomer?>(new MaxioCustomer { Id = 42, Reference = CustomerReference() }));
        _client.ListCustomerSubscriptionsAsync(42, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<MaxioSubscription>>(new[] { ActiveSubscription() }));

        var result = await CreateService().SubscribeAsync(UserKey, PlanHandle, CancellationToken.None);

        Assert.False(result.Created);
        await _client.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default!, default);
    }

    [Fact]
    public async Task GetMySubscriptionsAsync_ReturnsEmptyWhenNoMaxioCustomerExists()
    {
        _client.LookupCustomerByReferenceAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<MaxioCustomer?>(null));

        var subscriptions = await CreateService().GetMySubscriptionsAsync(UserKey, CancellationToken.None);

        Assert.Empty(subscriptions);
    }

    [Fact]
    public async Task GetPlansAsync_UsesSiteCurrencyWhenPricePointHasNoCurrencyPrices()
    {
        ConfigureCatalog();
        _client.ReadPricePointAsync(99, 123, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<MaxioPricePoint?>(new MaxioPricePoint { Id = 123 }));

        var plans = await CreateService().GetPlansAsync(CancellationToken.None);

        Assert.Single(plans);
        Assert.Equal("USD", plans[0].Currency);
    }

    [Fact]
    public async Task SubscribeAsync_RejectsUnknownPlan()
    {
        ConfigureCatalog();

        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() =>
            CreateService().SubscribeAsync(UserKey, "unknown-plan", CancellationToken.None));
    }

    private void ConfigureCatalog()
    {
        _client.ReadSiteCurrencyAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("USD"));
        _client.ListProductFamiliesAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<MaxioProductFamily>>(new[]
            {
                new MaxioProductFamily { Id = 7, Handle = FamilyHandle, Name = "Test Family" }
            }));
        _client.ListProductsAsync(7, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<MaxioProduct>>(new[]
            {
                new MaxioProduct
                {
                    Id = 99,
                    Handle = PlanHandle,
                    Name = "Pro Plan",
                    PriceInCents = 29900,
                    Interval = 1,
                    IntervalUnit = "month",
                    DefaultProductPricePointId = 123
                }
            }));
        _client.ReadPricePointAsync(99, 123, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<MaxioPricePoint?>(new MaxioPricePoint
            {
                Id = 123,
                CurrencyPrices = new List<MaxioCurrencyPrice>
                {
                    new() { Currency = "USD", Role = "baseline" }
                }
            }));
    }

    private SubscriptionService CreateService()
    {
        var settings = Options.Create(new MaxioSettings { ProductFamilyHandle = FamilyHandle });
        return new SubscriptionService(
            _client,
            settings,
            new KeyedAsyncLock(),
            new MemoryCache(new MemoryCacheOptions()),
            NullLogger<SubscriptionService>.Instance);
    }

    private static MaxioSubscription ActiveSubscription() => new()
    {
        Id = 95817932,
        State = "active",
        Currency = "USD",
        ProductPriceInCents = 29900,
        CurrentPeriodEndsAt = "2027-01-01T00:00:00Z",
        CreatedAt = "2026-12-01T00:00:00Z",
        Product = new MaxioProduct
        {
            Id = 99,
            Handle = PlanHandle,
            Name = "Pro Plan",
            PriceInCents = 29900
        }
    };

    private static string CustomerReference() => "eshop-onweb:customer:" + UserKey;

    private static string SubscriptionReference() => $"eshop-onweb:subscription:{UserKey}:{PlanHandle}";
}

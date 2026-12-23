using System.Net;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio.Models;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing.Maxio;

public class MaxioBillingGatewayTests
{
    private readonly IMaxioClient _client = Substitute.For<IMaxioClient>();
    private readonly MaxioOptions _options = TestOptionsMonitor.ValidOptions();

    public MaxioBillingGatewayTests()
    {
        _client.ReadSiteAsync(default).ReturnsForAnyArgs(new MaxioSiteResponse { Site = new MaxioSite { Currency = "USD" } });
    }

    private MaxioBillingGateway CreateGateway()
    {
        return new MaxioBillingGateway(_client, new TestOptionsMonitor(_options),
            new MemoryCache(new MemoryCacheOptions()), NullLogger<MaxioBillingGateway>.Instance);
    }

    private static MaxioProductResponse Product(long id, string? handle, long price, Action<MaxioProduct>? configure = null)
    {
        var product = new MaxioProduct { Id = id, Handle = handle, Name = $"Plan {id}", PriceInCents = price, Interval = 1, IntervalUnit = "month" };
        configure?.Invoke(product);
        return new MaxioProductResponse { Product = product };
    }

    [Fact]
    public async Task ListsTheActiveProductsOfTheConfiguredFamilyAsPlans()
    {
        _options.ProductFamilyHandle = "eshop-subscribe";
        _options.DefaultPlanHandle = "ESHOP-PRO";
        _client.ListProductsForProductFamilyAsync("handle:eshop-subscribe", 1, 200, Arg.Any<CancellationToken>()).Returns(new[]
        {
            Product(1, "eshop-pro", 29900, p => { p.Description = "Everything"; p.InitialChargeInCents = 500; }),
            Product(2, "basic-plan", 2900, p => { p.TrialInterval = 14; p.TrialIntervalUnit = "day"; p.TrialPriceInCents = 0; p.RequireCreditCard = true; }),
            Product(3, "retired", 100, p => p.ArchivedAt = DateTimeOffset.UtcNow),
            Product(4, null, 100),
            new MaxioProductResponse()
        });

        var plans = await CreateGateway().ListPlansAsync();

        Assert.Equal(new[] { "basic-plan", "eshop-pro" }, plans.Select(p => p.Handle));

        var basic = plans[0];
        Assert.Equal(2900, basic.PriceInCents);
        Assert.Equal("USD", basic.Currency);
        Assert.Equal((1, "month"), (basic.Interval, basic.IntervalUnit));
        Assert.Equal((14, "day", 0L), (basic.TrialInterval, basic.TrialIntervalUnit, basic.TrialPriceInCents));
        Assert.True(basic.RequiresPaymentMethod);
        Assert.False(basic.IsDefault);

        var pro = plans[1];
        Assert.Equal("Everything", pro.Description);
        Assert.Equal(500, pro.SetupFeeInCents);
        Assert.Null(pro.TrialInterval);
        Assert.False(pro.RequiresPaymentMethod);
        Assert.True(pro.IsDefault);
    }

    [Fact]
    public async Task ReadsEveryPageOfTheCatalog()
    {
        var fullPage = Enumerable.Range(1, MaxioBillingGateway.PageSize).Select(i => Product(i, $"plan-{i}", i)).ToArray();
        _client.ListProductsForProductFamilyAsync("handle:plans", 1, 200, Arg.Any<CancellationToken>()).Returns(fullPage);
        _client.ListProductsForProductFamilyAsync("handle:plans", 2, 200, Arg.Any<CancellationToken>()).Returns(new[] { Product(999, "last", 5) });

        var plans = await CreateGateway().ListPlansAsync();

        Assert.Equal(MaxioBillingGateway.PageSize + 1, plans.Count);
        await _client.DidNotReceive().ListProductsForProductFamilyAsync(Arg.Any<string>(), 3, Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CachesTheCatalogForTheConfiguredTime()
    {
        _options.PlanCacheSeconds = 60;
        _client.ListProductsForProductFamilyAsync(default!, default, default).ReturnsForAnyArgs(new[] { Product(1, "a", 1) });
        var gateway = CreateGateway();

        await gateway.ListPlansAsync();
        await gateway.ListPlansAsync();

        await _client.ReceivedWithAnyArgs(1).ListProductsForProductFamilyAsync(default!, default, default);
    }

    [Fact]
    public async Task UnknownProductFamilyIsAConfigurationProblem()
    {
        _client.ListProductsForProductFamilyAsync(default!, default, default)
            .ThrowsAsyncForAnyArgs(new MaxioApiException("listProductsForProductFamily", HttpStatusCode.NotFound, Array.Empty<string>()));

        var ex = await Assert.ThrowsAsync<BillingNotConfiguredException>(() => CreateGateway().ListPlansAsync());

        Assert.Contains("Maxio:ProductFamilyHandle", ex.Message);
    }

    [Fact]
    public async Task MissingSettingsAreReportedAsNotConfigured()
    {
        _options.ApiKey = " ";

        var ex = await Assert.ThrowsAsync<BillingNotConfiguredException>(() => CreateGateway().ListPlansAsync());

        Assert.Contains("Maxio:ApiKey", ex.Message);
        await _client.DidNotReceiveWithAnyArgs().ReadSiteAsync(default);
    }

    [Fact]
    public async Task CreatesTheSubscriptionByHandleForTheCustomerWithTheConfiguredCollectionMethod()
    {
        MaxioCreateSubscriptionRequest? sent = null;
        _client.CreateSubscriptionAsync(Arg.Do<MaxioCreateSubscriptionRequest>(r => sent = r), Arg.Any<CancellationToken>())
            .Returns(new MaxioSubscriptionResponse
            {
                Subscription = new MaxioSubscription
                {
                    Id = 99,
                    State = "active",
                    Reference = "ref-1",
                    Currency = "USD",
                    ProductPriceInCents = 29900,
                    CurrentPeriodEndsAt = new DateTimeOffset(2027, 1, 23, 0, 0, 0, TimeSpan.Zero),
                    NextAssessmentAt = new DateTimeOffset(2027, 1, 24, 0, 0, 0, TimeSpan.Zero),
                    Customer = new MaxioCustomer { Id = 42 },
                    Product = new MaxioProduct { Id = 7, Handle = "eshop-pro", Name = "Pro Plan", PriceInCents = 31900, Interval = 1, IntervalUnit = "month" }
                }
            });

        var subscription = await CreateGateway().CreateSubscriptionAsync(new NewBillingSubscription(42, "eshop-pro", "ref-1"));

        Assert.Equal("eshop-pro", sent!.Subscription.ProductHandle);
        Assert.Equal(42, sent.Subscription.CustomerId);
        Assert.Equal("ref-1", sent.Subscription.Reference);
        Assert.Equal("remittance", sent.Subscription.PaymentCollectionMethod);

        Assert.Equal(99, subscription.Id);
        Assert.Equal("active", subscription.State);
        Assert.Equal(42, subscription.CustomerId);
        Assert.Equal(("eshop-pro", "Pro Plan"), (subscription.PlanHandle, subscription.PlanName));
        Assert.Equal(29900, subscription.PriceInCents); // the subscribed price, not the product's current list price
        Assert.Equal("USD", subscription.Currency);
        Assert.Equal(new DateTimeOffset(2027, 1, 24, 0, 0, 0, TimeSpan.Zero), subscription.NextBillingAt);
    }

    [Fact]
    public async Task EndedSubscriptionsHaveNoNextBillingDateAndPlanlessOnesHaveNoPlan()
    {
        _client.ListCustomerSubscriptionsAsync(42, Arg.Any<CancellationToken>()).Returns(new[]
        {
            new MaxioSubscriptionResponse
            {
                Subscription = new MaxioSubscription { Id = 1, State = "canceled", NextAssessmentAt = DateTimeOffset.UtcNow.AddDays(3), Product = null }
            },
            new MaxioSubscriptionResponse()
        });

        var subscription = Assert.Single(await CreateGateway().ListCustomerSubscriptionsAsync(42));

        Assert.Null(subscription.NextBillingAt);
        Assert.Null(subscription.PlanHandle);
        Assert.Null(subscription.PriceInCents);
    }

    [Fact]
    public async Task LookupsMapMissesToNull()
    {
        _client.ReadCustomerByReferenceAsync("r", Arg.Any<CancellationToken>()).Returns((MaxioCustomerResponse?)null);
        _client.FindSubscriptionAsync("r", Arg.Any<CancellationToken>()).Returns((MaxioSubscriptionResponse?)null);
        var gateway = CreateGateway();

        Assert.Null(await gateway.FindCustomerByReferenceAsync("r"));
        Assert.Null(await gateway.FindSubscriptionByReferenceAsync("r"));
    }

    [Fact]
    public async Task UnprocessableEntityBecomesAValidationErrorCarryingMaxiosMessages()
    {
        _client.CreateCustomerAsync(default!, default).ThrowsAsyncForAnyArgs(
            new MaxioApiException("createCustomer", HttpStatusCode.UnprocessableEntity, new[] { "Email address: cannot be blank." }));

        var ex = await Assert.ThrowsAsync<BillingValidationException>(
            () => CreateGateway().CreateCustomerAsync(new NewBillingCustomer("r", "", "A", "B")));

        Assert.Equal(new[] { "Email address: cannot be blank." }, ex.Errors);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task OtherMaxioFailuresBecomeUnavailableWithoutLeakingDetails(HttpStatusCode statusCode)
    {
        _client.ListCustomerSubscriptionsAsync(default, default).ThrowsAsyncForAnyArgs(
            new MaxioApiException("listCustomerSubscriptions", statusCode, new[] { "internal detail" }));

        var ex = await Assert.ThrowsAsync<BillingUnavailableException>(() => CreateGateway().ListCustomerSubscriptionsAsync(1));

        Assert.DoesNotContain("internal detail", ex.Message);
    }

    [Fact]
    public async Task TransportFailuresBecomeUnavailable()
    {
        _client.FindSubscriptionAsync(default!, default).ThrowsAsyncForAnyArgs(new MaxioTransportException("findSubscription", "no response was received."));

        await Assert.ThrowsAsync<BillingUnavailableException>(() => CreateGateway().FindSubscriptionByReferenceAsync("r"));
    }
}

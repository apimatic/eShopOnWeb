using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Maxio;

public class MaxioSubscriptionServiceTests
{
    private readonly IMaxioApiClient _maxio = Substitute.For<IMaxioApiClient>();
    private readonly MaxioOptions _options = new()
    {
        ApiKey = "test-key",
        Subdomain = "test-site",
        ProductFamilyHandle = "eshop-subscribe"
    };

    [Fact]
    public async Task SubscribeAsync_CreatesCustomerAndSubscription_WhenUserHasNeither()
    {
        GivenPlans();
        _maxio.FindCustomerByReferenceAsync("eshop-user-demouser@microsoft.com", Arg.Any<CancellationToken>())
            .Returns((MaxioCustomer?)null);
        _maxio.CreateCustomerAsync(Arg.Any<MaxioCreateCustomerRequest>(), Arg.Any<CancellationToken>())
            .Returns(new MaxioCustomer { Id = 42, Email = "demouser@microsoft.com", Reference = "eshop-user-demouser@microsoft.com" });
        _maxio.GetCustomerSubscriptionsAsync(42, Arg.Any<CancellationToken>())
            .Returns(Array.Empty<MaxioSubscription>());
        _maxio.CreateSubscriptionAsync(Arg.Any<MaxioCreateSubscriptionRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => new MaxioSubscription
            {
                Id = 7,
                State = "active",
                Reference = call.Arg<MaxioCreateSubscriptionRequest>().Reference,
                ProductPriceInCents = 29900,
                Currency = "USD",
                Product = new MaxioProduct { Handle = "eshop-pro", Name = "Pro Plan", PriceInCents = 29900, Interval = 1, IntervalUnit = "month" }
            });

        var result = await CreateSut().SubscribeAsync("demouser@microsoft.com", "eshop-pro");

        Assert.False(result.AlreadySubscribed);
        Assert.Equal(7, result.Subscription.Id);
        Assert.Equal("eshop-pro", result.Subscription.PlanHandle);
        Assert.Equal(299m, result.Subscription.Price);
        await _maxio.Received(1).CreateCustomerAsync(
            Arg.Is<MaxioCreateCustomerRequest>(r =>
                r.Reference == "eshop-user-demouser@microsoft.com" &&
                r.Email == "demouser@microsoft.com"),
            Arg.Any<CancellationToken>());
        await _maxio.Received(1).CreateSubscriptionAsync(
            Arg.Is<MaxioCreateSubscriptionRequest>(r =>
                r.ProductHandle == "eshop-pro" &&
                r.CustomerId == 42 &&
                r.PaymentCollectionMethod == "remittance" &&
                r.Reference == "eshop-user-demouser@microsoft.com-sub-eshop-pro"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SubscribeAsync_ReturnsExistingSubscription_WhenAlreadySubscribed()
    {
        GivenPlans();
        _maxio.FindCustomerByReferenceAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new MaxioCustomer { Id = 42, Reference = "eshop-user-demouser@microsoft.com" });
        _maxio.GetCustomerSubscriptionsAsync(42, Arg.Any<CancellationToken>())
            .Returns(new[]
            {
                new MaxioSubscription
                {
                    Id = 7,
                    State = "active",
                    Reference = "eshop-user-demouser@microsoft.com-sub-eshop-pro",
                    ProductPriceInCents = 29900,
                    Product = new MaxioProduct { Handle = "eshop-pro", Name = "Pro Plan", PriceInCents = 29900, Interval = 1, IntervalUnit = "month" }
                }
            });

        var result = await CreateSut().SubscribeAsync("demouser@microsoft.com", "eshop-pro");

        Assert.True(result.AlreadySubscribed);
        Assert.Equal(7, result.Subscription.Id);
        await _maxio.DidNotReceive().CreateSubscriptionAsync(
            Arg.Any<MaxioCreateSubscriptionRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SubscribeAsync_Throws_WhenPlanIsNotInConfiguredFamily()
    {
        GivenPlans();

        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(
            () => CreateSut().SubscribeAsync("demouser@microsoft.com", "not-a-plan"));
    }

    [Fact]
    public async Task SubscribeAsync_RecoversExistingCustomer_WhenCreateLosesRace()
    {
        GivenPlans();
        _maxio.FindCustomerByReferenceAsync("eshop-user-demouser@microsoft.com", Arg.Any<CancellationToken>())
            .Returns((MaxioCustomer?)null, new MaxioCustomer { Id = 42, Reference = "eshop-user-demouser@microsoft.com" });
        _maxio.CreateCustomerAsync(Arg.Any<MaxioCreateCustomerRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new MaxioApiException(HttpStatusCode.UnprocessableEntity, "duplicate"));
        _maxio.GetCustomerSubscriptionsAsync(42, Arg.Any<CancellationToken>())
            .Returns(Array.Empty<MaxioSubscription>());
        _maxio.CreateSubscriptionAsync(Arg.Any<MaxioCreateSubscriptionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new MaxioSubscription { Id = 7, State = "active", Product = new MaxioProduct { Handle = "eshop-pro" } });

        var result = await CreateSut().SubscribeAsync("demouser@microsoft.com", "eshop-pro");

        Assert.False(result.AlreadySubscribed);
        await _maxio.Received(1).CreateSubscriptionAsync(
            Arg.Any<MaxioCreateSubscriptionRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetSubscriptionsAsync_ReturnsEmpty_WhenCustomerDoesNotExist()
    {
        _maxio.FindCustomerByReferenceAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((MaxioCustomer?)null);

        var result = await CreateSut().GetSubscriptionsAsync("demouser@microsoft.com");

        Assert.Empty(result);
        await _maxio.DidNotReceive().GetCustomerSubscriptionsAsync(
            Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    private void GivenPlans()
    {
        _maxio.GetProductsByFamilyHandleAsync(_options.ProductFamilyHandle, Arg.Any<CancellationToken>())
            .Returns(new List<MaxioProduct>
            {
                new()
                {
                    Id = 1,
                    Handle = "eshop-pro",
                    Name = "Pro Plan",
                    PriceInCents = 29900,
                    Interval = 1,
                    IntervalUnit = "month"
                }
            });
        _maxio.GetSiteAsync(Arg.Any<CancellationToken>())
            .Returns(new MaxioSite { Currency = "USD" });
    }

    private MaxioSubscriptionService CreateSut() =>
        new(_maxio, Options.Create(_options), NullLogger<MaxioSubscriptionService>.Instance);
}
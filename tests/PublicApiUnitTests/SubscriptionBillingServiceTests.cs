using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.PublicApi.UnitTests;

public class SubscriptionBillingServiceTests
{
    private const string User = "shopper@example.com";
    private const string Plan = "eshop-pro";

    private readonly IMaxioBillingClient _client = Substitute.For<IMaxioBillingClient>();
    private readonly SubscriptionBillingService _service;

    public SubscriptionBillingServiceTests()
    {
        var product = new MaxioProduct
        {
            Handle = Plan,
            Name = "Pro Plan",
            PriceInCents = 29900,
            Interval = 1,
            IntervalUnit = "month"
        };

        _client.ListProductsAsync(Arg.Any<CancellationToken>()).Returns(new[] { product });
        _client.GetSiteAsync(Arg.Any<CancellationToken>())
            .Returns(new MaxioSite { Currency = "USD", RelationshipInvoicingEnabled = true });

        _service = new SubscriptionBillingService(
            _client,
            new SubscriptionOperationGate(),
            NullLogger<SubscriptionBillingService>.Instance);
    }

    [Fact]
    public async Task ReturnsExistingSubscriptionInsteadOfCreatingDuplicate()
    {
        var existing = new MaxioSubscription
        {
            Id = 42,
            Reference = $"eshoponweb:subscription:{User}:{Plan}",
            State = "active",
            Product = new MaxioProduct { Handle = Plan, Name = "Pro Plan" },
            ProductPriceInCents = 29900,
            CreatedAt = DateTimeOffset.UtcNow
        };
        _client.FindSubscriptionByReferenceAsync(existing.Reference, Arg.Any<CancellationToken>())
            .Returns(existing);

        var outcome = await _service.SubscribeAsync(User, Plan, CancellationToken.None);

        Assert.False(outcome.Created);
        Assert.Equal(42, outcome.Subscription.Id);
        Assert.Equal(299m, outcome.Subscription.Price);
        await _client.DidNotReceive().CreateCustomerAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _client.DidNotReceive().CreateSubscriptionAsync(
            Arg.Any<int>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CreatesCustomerAndSubscriptionOnceForNewShopper()
    {
        _client.FindSubscriptionByReferenceAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((MaxioSubscription?)null);
        _client.FindCustomerByReferenceAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((MaxioCustomer?)null);
        _client.CreateCustomerAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new MaxioCustomer { Id = 7, Reference = $"eshoponweb:customer:{User}" });
        _client.CreateSubscriptionAsync(Arg.Any<int>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new MaxioSubscription
            {
                Id = 99,
                State = "active",
                Product = new MaxioProduct { Handle = Plan, Name = "Pro Plan" },
                ProductPriceInCents = 29900,
                CreatedAt = DateTimeOffset.UtcNow
            });

        var outcome = await _service.SubscribeAsync(User, Plan, CancellationToken.None);

        Assert.True(outcome.Created);
        Assert.Equal(99, outcome.Subscription.Id);
        await _client.Received(1).CreateCustomerAsync(
            Arg.Is<string>(reference => reference == $"eshoponweb:customer:{User}"),
            Arg.Is<string>(email => email == User),
            Arg.Any<string>(),
            Arg.Any<CancellationToken>());
        await _client.Received(1).CreateSubscriptionAsync(
            7,
            Plan,
            Arg.Is<string>(reference => reference == $"eshoponweb:subscription:{User}:{Plan}"),
            "remittance",
            Arg.Any<string>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RejectsPlanOutsideConfiguredCatalog()
    {
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() =>
            _service.SubscribeAsync(User, "some-other-plan", CancellationToken.None));
    }

    [Fact]
    public void UsesBaseUrlOverrideVerbatim()
    {
        var settings = new MaxioSettings
        {
            ApiKey = "test",
            Subdomain = "subdomain-that-must-not-be-used",
            ProductFamilyHandle = "family",
            BaseUrl = "https://proxy.example.test/maxio"
        };

        settings.Validate();

        Assert.Equal("https://proxy.example.test/maxio/", settings.ResolveBaseUrl());
    }

    [Fact]
    public void DerivesBaseUrlFromSubdomainWhenNoOverrideIsSet()
    {
        var settings = new MaxioSettings
        {
            ApiKey = "test",
            Subdomain = "sandbox-site",
            ProductFamilyHandle = "family"
        };

        settings.Validate();

        var originalEnvironment = Environment.GetEnvironmentVariable("MAXIO_ENVIRONMENT");
        try
        {
            Environment.SetEnvironmentVariable("MAXIO_ENVIRONMENT", "US");
            Assert.Equal("https://sandbox-site.chargify.com/", settings.ResolveBaseUrl());
        }
        finally
        {
            Environment.SetEnvironmentVariable("MAXIO_ENVIRONMENT", originalEnvironment);
        }
    }
}

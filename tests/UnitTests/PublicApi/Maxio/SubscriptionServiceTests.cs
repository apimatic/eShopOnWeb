using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.PublicApi.Maxio;

public class SubscriptionServiceTests
{
    private const string Username = "demouser@microsoft.com";
    private const string CustomerReference = "eshop-demouser@microsoft.com";

    private readonly IMaxioClient _maxioClient = Substitute.For<IMaxioClient>();
    private readonly SubscriptionService _service;

    public SubscriptionServiceTests()
    {
        _service = new SubscriptionService(
            _maxioClient,
            Options.Create(new MaxioOptions
            {
                ApiKey = "test-key",
                Subdomain = "acme",
                ProductFamilyHandle = "eshop-subscribe"
            }),
            NullLogger<SubscriptionService>.Instance);
    }

    private void SetupFamilyWithPlans()
    {
        _maxioClient.FindProductFamilyByHandleAsync("eshop-subscribe", Arg.Any<CancellationToken>())
            .Returns(new MaxioProductFamilyModel { Id = 3, Handle = "eshop-subscribe", Name = "eShopSubscribe" });

        _maxioClient.GetFamilyProductsAsync(3, Arg.Any<CancellationToken>())
            .Returns(new List<MaxioProductModel>
            {
                new() { Id = 1, Handle = "eshop-pro", Name = "Pro Plan", PriceInCents = 29900, Interval = 1, IntervalUnit = "month" },
                new() { Id = 2, Handle = "basic-plan", Name = "Basic Plan", PriceInCents = 2900, Interval = 1, IntervalUnit = "month" }
            });
    }

    private void SetupCustomer()
    {
        _maxioClient.FindCustomerByReferenceAsync(CustomerReference, Arg.Any<CancellationToken>())
            .Returns(new MaxioCustomerModel { Id = 42, Reference = CustomerReference });
    }

    [Fact]
    public async Task GetPlans_MapsPlansOrderedByPrice()
    {
        SetupFamilyWithPlans();

        var plans = await _service.GetPlansAsync();

        Assert.Equal(2, plans.Count);
        Assert.Equal("basic-plan", plans[0].Handle);
        Assert.Equal(29.00m, plans[0].Price);
        Assert.Equal("eshop-pro", plans[1].Handle);
        Assert.Equal(299.00m, plans[1].Price);
        Assert.Equal("month", plans[1].IntervalUnit);
    }

    [Fact]
    public async Task EnsureCustomer_WhenMissing_CreatesCustomerWithPrefixedReference()
    {
        _maxioClient.FindCustomerByReferenceAsync(CustomerReference, Arg.Any<CancellationToken>())
            .Returns((MaxioCustomerModel?)null);
        _maxioClient.CreateCustomerAsync(Username, "eShopOnWeb", Username, CustomerReference, Arg.Any<CancellationToken>())
            .Returns(new MaxioCustomerModel { Id = 43, Reference = CustomerReference });

        var customer = await _service.EnsureCustomerAsync(Username);

        Assert.Equal(43, customer.Id);
        await _maxioClient.Received(1).CreateCustomerAsync(Username, "eShopOnWeb", Username, CustomerReference, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task EnsureCustomer_WhenExisting_DoesNotCreate()
    {
        SetupCustomer();

        var customer = await _service.EnsureCustomerAsync(Username);

        Assert.Equal(42, customer.Id);
        await _maxioClient.DidNotReceive().CreateCustomerAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Subscribe_WhenLiveSubscriptionExists_ReturnsItWithoutCreating()
    {
        SetupFamilyWithPlans();
        SetupCustomer();
        _maxioClient.ListCustomerSubscriptionsAsync(42, Arg.Any<CancellationToken>())
            .Returns(new List<MaxioSubscriptionModel>
            {
                new()
                {
                    Id = 55,
                    State = "active",
                    Reference = $"{CustomerReference}-eshop-pro",
                    Product = new MaxioProductModel { Id = 1, Handle = "eshop-pro", Name = "Pro Plan", PriceInCents = 29900, Interval = 1, IntervalUnit = "month" },
                    ProductPriceInCents = 29900,
                    PaymentCollectionMethod = "remittance"
                }
            });

        var subscription = await _service.SubscribeAsync(Username, "eshop-pro");

        Assert.Equal(55, subscription.SubscriptionId);
        Assert.Equal("active", subscription.State);
        await _maxioClient.DidNotReceive().CreateSubscriptionAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Subscribe_WhenNoSubscription_CreatesOneWithDeterministicReference()
    {
        SetupFamilyWithPlans();
        SetupCustomer();
        _maxioClient.ListCustomerSubscriptionsAsync(42, Arg.Any<CancellationToken>())
            .Returns(new List<MaxioSubscriptionModel>());
        _maxioClient.FindSubscriptionByReferenceAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((MaxioSubscriptionModel?)null);
        _maxioClient.CreateSubscriptionAsync(CustomerReference, "eshop-pro", $"{CustomerReference}-eshop-pro", Arg.Any<CancellationToken>())
            .Returns(new MaxioSubscriptionModel
            {
                Id = 56,
                State = "active",
                Reference = $"{CustomerReference}-eshop-pro",
                Product = new MaxioProductModel { Id = 1, Handle = "eshop-pro", Name = "Pro Plan", PriceInCents = 29900, Interval = 1, IntervalUnit = "month" },
                ProductPriceInCents = 29900,
                PaymentCollectionMethod = "remittance"
            });

        var subscription = await _service.SubscribeAsync(Username, "eshop-pro");

        Assert.Equal(56, subscription.SubscriptionId);
        await _maxioClient.Received(1).CreateSubscriptionAsync(
            CustomerReference, "eshop-pro", $"{CustomerReference}-eshop-pro", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Subscribe_WhenDefaultPlanRequested_UsesProPlan()
    {
        SetupFamilyWithPlans();
        SetupCustomer();
        _maxioClient.ListCustomerSubscriptionsAsync(42, Arg.Any<CancellationToken>())
            .Returns(new List<MaxioSubscriptionModel>());
        _maxioClient.FindSubscriptionByReferenceAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((MaxioSubscriptionModel?)null);
        _maxioClient.CreateSubscriptionAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new MaxioSubscriptionModel
            {
                Id = 57,
                State = "active",
                Product = new MaxioProductModel { Id = 1, Handle = "eshop-pro" }
            });

        await _service.SubscribeAsync(Username, null);

        await _maxioClient.Received(1).CreateSubscriptionAsync(
            Arg.Any<string>(), "eshop-pro", Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Subscribe_WhenReferenceTakenByCanceledSubscription_ResubscribesWithDerivedReference()
    {
        SetupFamilyWithPlans();
        SetupCustomer();
        _maxioClient.ListCustomerSubscriptionsAsync(42, Arg.Any<CancellationToken>())
            .Returns(new List<MaxioSubscriptionModel>());
        _maxioClient.FindSubscriptionByReferenceAsync($"{CustomerReference}-eshop-pro", Arg.Any<CancellationToken>())
            .Returns(new MaxioSubscriptionModel { Id = 58, State = "canceled" });
        _maxioClient.CreateSubscriptionAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new MaxioSubscriptionModel
            {
                Id = 59,
                State = "active",
                Product = new MaxioProductModel { Id = 1, Handle = "eshop-pro" }
            });

        await _service.SubscribeAsync(Username, "eshop-pro");

        await _maxioClient.Received(1).CreateSubscriptionAsync(
            Arg.Any<string>(), Arg.Any<string>(), $"{CustomerReference}-eshop-pro-resub-58", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Subscribe_WithUnknownPlan_ThrowsConfigurationError()
    {
        SetupFamilyWithPlans();

        await Assert.ThrowsAsync<MaxioConfigurationException>(
            () => _service.SubscribeAsync(Username, "no-such-plan"));
    }

    [Fact]
    public async Task GetMySubscriptions_WhenNoCustomer_ReturnsEmpty()
    {
        _maxioClient.FindCustomerByReferenceAsync(CustomerReference, Arg.Any<CancellationToken>())
            .Returns((MaxioCustomerModel?)null);

        var subscriptions = await _service.GetMySubscriptionsAsync(Username);

        Assert.Empty(subscriptions);
    }

    [Fact]
    public async Task GetMySubscriptions_MapsCustomerSubscriptions()
    {
        SetupCustomer();
        _maxioClient.ListCustomerSubscriptionsAsync(42, Arg.Any<CancellationToken>())
            .Returns(new List<MaxioSubscriptionModel>
            {
                new()
                {
                    Id = 55,
                    State = "active",
                    Product = new MaxioProductModel { Id = 1, Handle = "eshop-pro", Name = "Pro Plan", Interval = 1, IntervalUnit = "month" },
                    ProductPriceInCents = 29900,
                    CreatedAt = System.DateTimeOffset.Parse("2026-12-23T00:00:00Z")
                }
            });

        var subscriptions = await _service.GetMySubscriptionsAsync(Username);

        Assert.Single(subscriptions);
        Assert.Equal(55, subscriptions[0].SubscriptionId);
        Assert.Equal("eshop-pro", subscriptions[0].PlanHandle);
        Assert.Equal(299.00m, subscriptions[0].Price);
    }
}
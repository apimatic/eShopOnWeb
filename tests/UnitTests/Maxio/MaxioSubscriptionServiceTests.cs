using System.Net;
using Microsoft.eShopWeb.Maxio;
using Microsoft.eShopWeb.Maxio.Models;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Maxio;

public class MaxioSubscriptionServiceTests
{
    // Synthetic handle on purpose: unit tests must not depend on (or embed) the
    // configured Maxio site's real product-family handle.
    private const string FamilyHandle = "test-family";

    private readonly IMaxioClient _client = Substitute.For<IMaxioClient>();
    private readonly MaxioSubscriptionService _service;

    public MaxioSubscriptionServiceTests()
    {
        _service = new MaxioSubscriptionService(
            _client,
            Options.Create(new MaxioOptions { ProductFamilyHandle = FamilyHandle }),
            new MemoryCache(new MemoryCacheOptions()),
            NullLogger<MaxioSubscriptionService>.Instance);
    }

    private static ShopperIdentity Shopper(string userId = "user-1") =>
        new(userId, $"{userId}@example.com", $"{userId}@example.com", "Demo", "Shopper");

    private static MaxioProduct Product(string? handle, string name, long priceInCents, string? familyHandle = FamilyHandle, DateTimeOffset? archivedAt = null) => new()
    {
        Id = Math.Abs((handle ?? name).GetHashCode() % 100000),
        Handle = handle,
        Name = name,
        PriceInCents = priceInCents,
        Interval = 1,
        IntervalUnit = "month",
        ArchivedAt = archivedAt,
        ProductFamily = familyHandle is null ? null : new MaxioProductFamily { Id = 1, Handle = familyHandle, Name = "Family" },
    };

    private static MaxioSubscription Subscription(long id, string productHandle, string state = "active") => new()
    {
        Id = id,
        State = state,
        Product = Product(productHandle, productHandle, 29900),
        ProductPriceInCents = 29900,
        CreatedAt = DateTimeOffset.UtcNow,
    };

    private static MaxioCustomer Customer(long id = 42) => new()
    {
        Id = id,
        FirstName = "Demo",
        LastName = "Shopper",
        Email = "demo@example.com",
        Reference = $"eshop-user-{id}",
    };

    private static MaxioApiException Unprocessable(params string[] errors) =>
        new((int)HttpStatusCode.UnprocessableEntity, errors, "Maxio API request failed with status code 422.");

    [Fact]
    public async Task GetPlans_ReturnsOnlyProductsOfConfiguredFamily_SkipsArchived_SortsByPrice()
    {
        _client.ListProductsAsync(Arg.Any<CancellationToken>()).Returns(new List<MaxioProduct>
        {
            Product("eshop-pro", "Pro Plan", 29900),
            Product("basic-plan", "Basic Plan", 2900),
            Product("other-family-plan", "Other", 100, familyHandle: "some-other-family"),
            Product("archived-plan", "Archived", 500, archivedAt: DateTimeOffset.UtcNow),
            Product(null, "No handle", 600),
        });

        var plans = await _service.GetPlansAsync();

        Assert.Equal(new[] { "basic-plan", "eshop-pro" }, plans.Select(p => p.Handle));
        Assert.Equal(2900, plans[0].PriceInCents);
        Assert.Equal(29.00m, plans[0].Price);
        Assert.Equal(299.00m, plans[1].Price);
    }

    [Fact]
    public async Task Subscribe_CreatesCustomerThenSubscription_WhenShopperIsNew()
    {
        var shopper = Shopper();
        var customer = Customer();
        _client.ListProductsAsync(Arg.Any<CancellationToken>()).Returns(new List<MaxioProduct> { Product("eshop-pro", "Pro Plan", 29900) });
        _client.FindCustomerByReferenceAsync(shopper.CustomerReference, Arg.Any<CancellationToken>()).Returns((MaxioCustomer?)null);
        _client.CreateCustomerAsync(Arg.Any<CreateMaxioCustomerRequest>(), Arg.Any<CancellationToken>()).Returns(customer);
        _client.ListCustomerSubscriptionsAsync(customer.Id, Arg.Any<CancellationToken>()).Returns(new List<MaxioSubscription>());
        var subscription = Subscription(1000, "eshop-pro");
        _client.CreateSubscriptionAsync(Arg.Any<CreateMaxioSubscriptionRequest>(), Arg.Any<CancellationToken>()).Returns(subscription);

        var result = await _service.SubscribeAsync(shopper, "eshop-pro");

        Assert.False(result.AlreadyExisted);
        Assert.Same(subscription, result.Subscription);

        await _client.Received(1).CreateCustomerAsync(
            Arg.Is<CreateMaxioCustomerRequest>(r => r.Reference == shopper.CustomerReference && r.Email == shopper.Email),
            Arg.Any<CancellationToken>());
        await _client.Received(1).CreateSubscriptionAsync(
            Arg.Is<CreateMaxioSubscriptionRequest>(r =>
                r.ProductHandle == "eshop-pro" &&
                r.CustomerReference == customer.Reference &&
                r.NextBillingAt == null),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Subscribe_ReturnsExistingSubscription_WhenShopperAlreadyHoldsThePlan()
    {
        var shopper = Shopper();
        var customer = Customer();
        var existing = Subscription(1000, "eshop-pro");
        _client.ListProductsAsync(Arg.Any<CancellationToken>()).Returns(new List<MaxioProduct> { Product("eshop-pro", "Pro Plan", 29900) });
        _client.FindCustomerByReferenceAsync(shopper.CustomerReference, Arg.Any<CancellationToken>()).Returns(customer);
        _client.ListCustomerSubscriptionsAsync(customer.Id, Arg.Any<CancellationToken>())
            .Returns(new List<MaxioSubscription> { existing });

        var result = await _service.SubscribeAsync(shopper, "eshop-pro");

        Assert.True(result.AlreadyExisted);
        Assert.Same(existing, result.Subscription);
        await _client.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default!, default);
        await _client.DidNotReceiveWithAnyArgs().CreateCustomerAsync(default!, default);
    }

    [Theory]
    [InlineData("canceled")]
    [InlineData("expired")]
    public async Task Subscribe_CreatesNewSubscription_WhenPreviousOneTerminated(string terminatedState)
    {
        var shopper = Shopper();
        var customer = Customer();
        _client.ListProductsAsync(Arg.Any<CancellationToken>()).Returns(new List<MaxioProduct> { Product("eshop-pro", "Pro Plan", 29900) });
        _client.FindCustomerByReferenceAsync(shopper.CustomerReference, Arg.Any<CancellationToken>()).Returns(customer);
        _client.ListCustomerSubscriptionsAsync(customer.Id, Arg.Any<CancellationToken>())
            .Returns(new List<MaxioSubscription> { Subscription(1000, "eshop-pro", terminatedState) });
        var fresh = Subscription(1001, "eshop-pro");
        _client.CreateSubscriptionAsync(Arg.Any<CreateMaxioSubscriptionRequest>(), Arg.Any<CancellationToken>()).Returns(fresh);

        var result = await _service.SubscribeAsync(shopper, "eshop-pro");

        Assert.False(result.AlreadyExisted);
        Assert.Same(fresh, result.Subscription);
    }

    [Fact]
    public async Task Subscribe_Throws_WhenPlanIsNotInConfiguredFamily()
    {
        _client.ListProductsAsync(Arg.Any<CancellationToken>()).Returns(new List<MaxioProduct> { Product("eshop-pro", "Pro Plan", 29900) });

        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() => _service.SubscribeAsync(Shopper(), "not-a-plan"));
    }

    [Fact]
    public async Task Subscribe_ReusesCustomer_WhenCreateLostTheReferenceUniquenessRace()
    {
        var shopper = Shopper();
        var customer = Customer();
        _client.ListProductsAsync(Arg.Any<CancellationToken>()).Returns(new List<MaxioProduct> { Product("eshop-pro", "Pro Plan", 29900) });
        // First lookup: null. Create: 422 (reference already taken by a concurrent request).
        // Second lookup: the customer created by the winner of the race.
        var lookupCalls = 0;
        _client.FindCustomerByReferenceAsync(shopper.CustomerReference, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                lookupCalls++;
                return Task.FromResult<MaxioCustomer?>(lookupCalls >= 2 ? customer : null);
            });
        _client.CreateCustomerAsync(Arg.Any<CreateMaxioCustomerRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<MaxioCustomer>(Unprocessable("Reference has already been taken")));
        _client.ListCustomerSubscriptionsAsync(customer.Id, Arg.Any<CancellationToken>()).Returns(new List<MaxioSubscription>());
        _client.CreateSubscriptionAsync(Arg.Any<CreateMaxioSubscriptionRequest>(), Arg.Any<CancellationToken>()).Returns(Subscription(1000, "eshop-pro"));

        var result = await _service.SubscribeAsync(shopper, "eshop-pro");

        Assert.False(result.AlreadyExisted);
        await _client.Received(1).CreateCustomerAsync(Arg.Any<CreateMaxioCustomerRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Subscribe_DefersFirstBilling_WhenSiteRequiresAPaymentMethodForTheInitialBalance()
    {
        var shopper = Shopper();
        var customer = Customer();
        _client.ListProductsAsync(Arg.Any<CancellationToken>()).Returns(new List<MaxioProduct> { Product("eshop-pro", "Pro Plan", 29900) });
        _client.FindCustomerByReferenceAsync(shopper.CustomerReference, Arg.Any<CancellationToken>()).Returns(customer);
        _client.ListCustomerSubscriptionsAsync(customer.Id, Arg.Any<CancellationToken>()).Returns(new List<MaxioSubscription>());

        CreateMaxioSubscriptionRequest? capturedSecondRequest = null;
        var createCalls = 0;
        _client.CreateSubscriptionAsync(Arg.Any<CreateMaxioSubscriptionRequest>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                createCalls++;
                if (createCalls == 1)
                {
                    return Task.FromException<MaxioSubscription>(
                        Unprocessable("No payment method was on file for the $299.00 balance"));
                }

                capturedSecondRequest = callInfo.Arg<CreateMaxioSubscriptionRequest>();
                return Task.FromResult(Subscription(1000, "eshop-pro"));
            });

        var result = await _service.SubscribeAsync(shopper, "eshop-pro");

        Assert.False(result.AlreadyExisted);
        Assert.Equal(2, createCalls);
        Assert.NotNull(capturedSecondRequest!.NextBillingAt);
        Assert.True(capturedSecondRequest.NextBillingAt > DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task GetMySubscriptions_ReturnsEmpty_WhenShopperHasNoCustomerYet()
    {
        var shopper = Shopper();
        _client.FindCustomerByReferenceAsync(shopper.CustomerReference, Arg.Any<CancellationToken>()).Returns((MaxioCustomer?)null);

        var subscriptions = await _service.GetMySubscriptionsAsync(shopper);

        Assert.Empty(subscriptions);
        await _client.DidNotReceiveWithAnyArgs().ListCustomerSubscriptionsAsync(default, default);
    }

    [Fact]
    public async Task GetMySubscriptions_ReturnsCustomerSubscriptions()
    {
        var shopper = Shopper();
        var customer = Customer();
        _client.FindCustomerByReferenceAsync(shopper.CustomerReference, Arg.Any<CancellationToken>()).Returns(customer);
        _client.ListCustomerSubscriptionsAsync(customer.Id, Arg.Any<CancellationToken>())
            .Returns(new List<MaxioSubscription> { Subscription(1, "basic-plan"), Subscription(2, "eshop-pro") });

        var subscriptions = await _service.GetMySubscriptionsAsync(shopper);

        Assert.Equal(2, subscriptions.Count);
    }
}
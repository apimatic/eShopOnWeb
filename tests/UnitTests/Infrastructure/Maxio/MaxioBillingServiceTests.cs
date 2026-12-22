using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.eShopWeb.Infrastructure.Maxio.Models;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Maxio;

public class MaxioBillingServiceTests
{
    private const string FamilyHandle = "eshop-subscribe";
    private const string UserName = "demouser@microsoft.com";

    private readonly IMaxioGateway _gateway = Substitute.For<IMaxioGateway>();
    private readonly MaxioOptions _options = new()
    {
        ApiKey = "test-key",
        Subdomain = "test-site",
        ProductFamilyHandle = FamilyHandle
    };

    private readonly MaxioBillingService _service;

    public MaxioBillingServiceTests()
    {
        _service = new MaxioBillingService(_gateway, _options, Substitute.For<ILogger<MaxioBillingService>>());
    }

    // --- GetPlansAsync ---------------------------------------------------------

    [Fact]
    public async Task GetPlansAsync_FiltersToConfiguredFamily_AndExcludesArchived()
    {
        _gateway.ListProductsAsync(Arg.Any<CancellationToken>()).Returns(new List<MaxioProduct>
        {
            Product("eshop-pro", "Pro Plan", 29900),
            Product("basic-plan", "Basic Plan", 2900),
            Product("other-family-product", "Other", 100, familyHandle: "some-other-family"),
            Product("archived-plan", "Archived", 500, archived: true)
        });

        var plans = await _service.GetPlansAsync();

        Assert.Equal(new[] { "basic-plan", "eshop-pro" }, plans.Select(plan => plan.Handle));
        var pro = plans.Single(plan => plan.Handle == "eshop-pro");
        Assert.Equal(29900, pro.PriceInCents);
        Assert.Equal("Pro Plan", pro.Name);
        Assert.Equal(FamilyHandle, pro.FamilyHandle);
    }

    [Fact]
    public async Task GetPlansAsync_Throws_WhenProductFamilyNotConfigured()
    {
        _options.ProductFamilyHandle = null;

        await Assert.ThrowsAsync<MaxioNotConfiguredException>(() => _service.GetPlansAsync());
    }

    // --- SubscribeAsync: happy path ----------------------------------------------

    [Fact]
    public async Task SubscribeAsync_CreatesCustomerAndSubscription_WhenUserIsNew()
    {
        SetupPlans();
        _gateway.GetCustomerByReferenceAsync("eshop-demouser-microsoft-com", Arg.Any<CancellationToken>())
            .Returns((MaxioCustomer?)null);
        _gateway.CreateCustomerAsync(Arg.Any<MaxioCustomer>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var request = callInfo.Arg<MaxioCustomer>();
                return new MaxioCustomer { Id = 555, Reference = request.Reference, Email = request.Email };
            });
        _gateway.ListSubscriptionsAsync(555, Arg.Any<CancellationToken>())
            .Returns(new List<MaxioSubscription>());
        _gateway.FindSubscriptionByReferenceAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((MaxioSubscription?)null);
        _gateway.CreateSubscriptionAsync(Arg.Any<MaxioSubscription>(), Arg.Any<CancellationToken>())
            .Returns(callInfo => CreatedSubscription(callInfo.Arg<MaxioSubscription>()));

        var result = await _service.SubscribeAsync(UserName, "eshop-pro");

        Assert.True(result.WasCreated);
        Assert.Equal("active", result.Subscription.State);
        Assert.Equal("eshop-pro", result.Subscription.PlanHandle);
        Assert.Equal(29900, result.Subscription.PriceInCents);
        Assert.NotNull(result.Subscription.NextBillingDate);

        await _gateway.Received(1).CreateCustomerAsync(
            Arg.Is<MaxioCustomer>(customer =>
                customer.Reference == "eshop-demouser-microsoft-com" &&
                customer.Email == UserName &&
                !string.IsNullOrEmpty(customer.FirstName) &&
                !string.IsNullOrEmpty(customer.LastName)),
            Arg.Any<CancellationToken>());

        await _gateway.Received(1).CreateSubscriptionAsync(
            Arg.Is<MaxioSubscription>(subscription =>
                subscription.ProductHandle == "eshop-pro" &&
                subscription.CustomerId == 555 &&
                subscription.Reference == "eshop-demouser-microsoft-com-eshop-pro" &&
                // The demo plans need no payment method; see MaxioBillingService.CollectionMethod.
                subscription.PaymentCollectionMethod == "remittance"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SubscribeAsync_ThrowsPlanNotFound_WhenHandleIsUnknown()
    {
        SetupPlans();

        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(
            () => _service.SubscribeAsync(UserName, "no-such-plan"));

        await _gateway.DidNotReceiveWithAnyArgs().CreateCustomerAsync(default!, default);
        await _gateway.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default!, default);
    }

    [Fact]
    public async Task SubscribeAsync_Throws_WhenProductHandleIsEmpty()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _service.SubscribeAsync(UserName, " "));
    }

    // --- SubscribeAsync: idempotency ------------------------------------------------

    [Fact]
    public async Task SubscribeAsync_ReturnsExistingLiveSubscription_WithoutCreatingAnything()
    {
        SetupPlans();
        var existingCustomer = new MaxioCustomer { Id = 555, Reference = "eshop-demouser-microsoft-com" };
        _gateway.GetCustomerByReferenceAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(existingCustomer);
        _gateway.ListSubscriptionsAsync(555, Arg.Any<CancellationToken>()).Returns(new List<MaxioSubscription>
        {
            Subscription(id: 9001, state: "active", productHandle: "eshop-pro")
        });

        var result = await _service.SubscribeAsync(UserName, "eshop-pro");

        Assert.False(result.WasCreated);
        Assert.Equal(9001, result.Subscription.Id);
        await _gateway.DidNotReceiveWithAnyArgs().CreateCustomerAsync(default!, default);
        await _gateway.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default!, default);
    }

    [Fact]
    public async Task SubscribeAsync_CreatesOnce_WhenCalledTwiceForSameUserAndPlan()
    {
        SetupPlans();
        var existingCustomer = new MaxioCustomer { Id = 555, Reference = "eshop-demouser-microsoft-com" };
        _gateway.GetCustomerByReferenceAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(existingCustomer);

        var subscriptions = new List<MaxioSubscription>();
        _gateway.ListSubscriptionsAsync(555, Arg.Any<CancellationToken>())
            .Returns(callInfo => Task.FromResult<IReadOnlyList<MaxioSubscription>>(new List<MaxioSubscription>(subscriptions)));
        _gateway.FindSubscriptionByReferenceAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((MaxioSubscription?)null);
        _gateway.CreateSubscriptionAsync(Arg.Any<MaxioSubscription>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var created = CreatedSubscription(callInfo.Arg<MaxioSubscription>());
                subscriptions.Add(created);
                return created;
            });

        var first = await _service.SubscribeAsync(UserName, "eshop-pro");
        var second = await _service.SubscribeAsync(UserName, "eshop-pro");

        Assert.True(first.WasCreated);
        Assert.False(second.WasCreated);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);

        await _gateway.Received(1).CreateSubscriptionAsync(Arg.Any<MaxioSubscription>(), Arg.Any<CancellationToken>());
        await _gateway.DidNotReceiveWithAnyArgs().CreateCustomerAsync(default!, default);
    }

    [Fact]
    public async Task SubscribeAsync_CreatesNewSubscription_WhenPreviousOneWasCanceled()
    {
        SetupPlans();
        var existingCustomer = new MaxioCustomer { Id = 555, Reference = "eshop-demouser-microsoft-com" };
        _gateway.GetCustomerByReferenceAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(existingCustomer);
        _gateway.ListSubscriptionsAsync(555, Arg.Any<CancellationToken>()).Returns(new List<MaxioSubscription>
        {
            Subscription(id: 9001, state: "canceled", productHandle: "eshop-pro")
        });
        // The deterministic reference is occupied by the canceled subscription.
        _gateway.FindSubscriptionByReferenceAsync("eshop-demouser-microsoft-com-eshop-pro", Arg.Any<CancellationToken>())
            .Returns(Subscription(id: 9001, state: "canceled", productHandle: "eshop-pro"));
        _gateway.FindSubscriptionByReferenceAsync("eshop-demouser-microsoft-com-eshop-pro-2", Arg.Any<CancellationToken>())
            .Returns((MaxioSubscription?)null);
        _gateway.CreateSubscriptionAsync(Arg.Any<MaxioSubscription>(), Arg.Any<CancellationToken>())
            .Returns(callInfo => CreatedSubscription(callInfo.Arg<MaxioSubscription>(), id: 9002));

        var result = await _service.SubscribeAsync(UserName, "eshop-pro");

        Assert.True(result.WasCreated);
        await _gateway.Received(1).CreateSubscriptionAsync(
            Arg.Is<MaxioSubscription>(subscription => subscription.Reference == "eshop-demouser-microsoft-com-eshop-pro-2"),
            Arg.Any<CancellationToken>());
    }

    // --- Customer idempotency ----------------------------------------------------------

    [Fact]
    public async Task SubscribeAsync_ReusesExistingCustomer_WithoutCreating()
    {
        SetupPlans();
        var existingCustomer = new MaxioCustomer { Id = 555, Reference = "eshop-demouser-microsoft-com" };
        _gateway.GetCustomerByReferenceAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(existingCustomer);
        _gateway.ListSubscriptionsAsync(555, Arg.Any<CancellationToken>()).Returns(new List<MaxioSubscription>());
        _gateway.FindSubscriptionByReferenceAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((MaxioSubscription?)null);
        _gateway.CreateSubscriptionAsync(Arg.Any<MaxioSubscription>(), Arg.Any<CancellationToken>())
            .Returns(callInfo => CreatedSubscription(callInfo.Arg<MaxioSubscription>()));

        await _service.SubscribeAsync(UserName, "eshop-pro");

        await _gateway.DidNotReceiveWithAnyArgs().CreateCustomerAsync(default!, default);
    }

    [Fact]
    public async Task SubscribeAsync_Recovers_WhenCustomerCreateLosesUniquenessRace()
    {
        SetupPlans();
        var racedCustomer = new MaxioCustomer { Id = 777, Reference = "eshop-demouser-microsoft-com" };
        var lookupCount = 0;
        _gateway.GetCustomerByReferenceAsync("eshop-demouser-microsoft-com", Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                // First lookup: not found. Second lookup (after the 422): the concurrent creator won.
                lookupCount++;
                return Task.FromResult<MaxioCustomer?>(lookupCount >= 2 ? racedCustomer : null);
            });
        _gateway.CreateCustomerAsync(Arg.Any<MaxioCustomer>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new MaxioApiException(422, new[] { "Reference has already been taken." }, "422"));
        _gateway.ListSubscriptionsAsync(777, Arg.Any<CancellationToken>()).Returns(new List<MaxioSubscription>());
        _gateway.FindSubscriptionByReferenceAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((MaxioSubscription?)null);
        _gateway.CreateSubscriptionAsync(Arg.Any<MaxioSubscription>(), Arg.Any<CancellationToken>())
            .Returns(callInfo => CreatedSubscription(callInfo.Arg<MaxioSubscription>()));

        var result = await _service.SubscribeAsync(UserName, "eshop-pro");

        Assert.True(result.WasCreated);
        Assert.Equal(777, result.Subscription.CustomerId);
    }

    // --- GetSubscriptionsAsync -----------------------------------------------------------

    [Fact]
    public async Task GetSubscriptionsAsync_ReturnsEmpty_WhenUserHasNoCustomer()
    {
        _gateway.GetCustomerByReferenceAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((MaxioCustomer?)null);

        var subscriptions = await _service.GetSubscriptionsAsync(UserName);

        Assert.Empty(subscriptions);
        await _gateway.DidNotReceiveWithAnyArgs().ListSubscriptionsAsync(default);
    }

    [Fact]
    public async Task GetSubscriptionsAsync_MapsAndSorts_NewestFirst()
    {
        var existingCustomer = new MaxioCustomer { Id = 555, Reference = "eshop-demouser-microsoft-com" };
        _gateway.GetCustomerByReferenceAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(existingCustomer);
        _gateway.ListSubscriptionsAsync(555, Arg.Any<CancellationToken>()).Returns(new List<MaxioSubscription>
        {
            Subscription(id: 1, state: "canceled", productHandle: "basic-plan", createdAt: new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)),
            Subscription(id: 2, state: "active", productHandle: "eshop-pro", createdAt: new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero))
        });

        var subscriptions = await _service.GetSubscriptionsAsync(UserName);

        Assert.Equal(new long[] { 2, 1 }, subscriptions.Select(subscription => subscription.Id));
        Assert.Equal("eshop-pro", subscriptions.First().PlanHandle);
    }

    // --- Reference sanitization --------------------------------------------------------------

    [Theory]
    [InlineData("demouser@microsoft.com", "demouser-microsoft-com")]
    [InlineData("  Admin@Example.COM ", "admin-example-com")]
    [InlineData("weird!!name///here", "weird-name-here")]
    [InlineData("@@@@", "user")]
    public void SanitizeReference_ProducesDeterministicSafeValues(string input, string expected)
    {
        Assert.Equal(expected, MaxioReferences.SanitizeReference(input));
        Assert.Equal(expected, MaxioReferences.SanitizeReference(input));
    }

    [Fact]
    public void SanitizeReference_TruncatesLongValuesWithStableHashSuffix()
    {
        var longValue = new string('a', 300);

        var sanitized = MaxioReferences.SanitizeReference(longValue);

        Assert.True(sanitized.Length <= 180);
        Assert.Equal(sanitized, MaxioReferences.SanitizeReference(longValue));
        Assert.Matches("^[a-z0-9-]+$", sanitized);
    }

    [Fact]
    public void BuildCustomerReference_IsPrefixedAndStable()
    {
        Assert.Equal(
            "eshop-demouser-microsoft-com",
            MaxioReferences.BuildCustomerReference(UserName));
    }

    // --- Fixtures -------------------------------------------------------------------------

    private void SetupPlans()
    {
        _gateway.ListProductsAsync(Arg.Any<CancellationToken>()).Returns(new List<MaxioProduct>
        {
            Product("eshop-pro", "Pro Plan", 29900),
            Product("basic-plan", "Basic Plan", 2900)
        });
    }

    private static MaxioProduct Product(
        string handle,
        string name,
        long priceInCents,
        string familyHandle = FamilyHandle,
        bool archived = false) => new()
        {
            Id = Math.Abs(handle.GetHashCode()) % 100000,
            Handle = handle,
            Name = name,
            PriceInCents = priceInCents,
            Interval = 1,
            IntervalUnit = "month",
            ArchivedAt = archived ? DateTimeOffset.UtcNow : null,
            ProductFamily = new MaxioProductFamily { Handle = familyHandle, Name = "eShop Subscribe" }
        };

    private static MaxioSubscription Subscription(
        long id,
        string state,
        string productHandle,
        DateTimeOffset? createdAt = null) => new()
        {
            Id = id,
            State = state,
            Reference = $"ref-{id}",
            ProductPriceInCents = 29900,
            CreatedAt = createdAt ?? new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero),
            NextAssessmentAt = new DateTimeOffset(2026, 7, 1, 0, 0, 0, TimeSpan.Zero),
            Product = new MaxioProduct
            {
                Id = 1,
                Handle = productHandle,
                Name = productHandle,
                PriceInCents = 29900,
                Interval = 1,
                IntervalUnit = "month"
            }
        };

    private static MaxioSubscription CreatedSubscription(MaxioSubscription request, long id = 9100) => new()
    {
        Id = id,
        State = "active",
        Reference = request.Reference,
        ProductPriceInCents = 29900,
        CreatedAt = new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero),
        CurrentPeriodStartedAt = new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero),
        CurrentPeriodEndedAt = new DateTimeOffset(2026, 7, 15, 12, 0, 0, TimeSpan.Zero),
        NextAssessmentAt = new DateTimeOffset(2026, 7, 15, 12, 0, 0, TimeSpan.Zero),
        ActivatedAt = new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero),
        Customer = new MaxioCustomer { Id = request.CustomerId ?? 0, Reference = "eshop-demouser-microsoft-com" },
        Product = new MaxioProduct
        {
            Id = 2,
            Handle = request.ProductHandle,
            Name = request.ProductHandle,
            PriceInCents = 29900,
            Interval = 1,
            IntervalUnit = "month"
        }
    };
}
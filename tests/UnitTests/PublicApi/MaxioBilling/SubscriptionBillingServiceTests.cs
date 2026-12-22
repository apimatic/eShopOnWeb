using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.MaxioBilling;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.PublicApi.MaxioBilling;

/// <summary>
/// Verifies the subscription billing orchestration: idempotent customer ensure,
/// duplicate-subscription prevention, plan validation against the configured product
/// family and projection of Maxio subscription data.
/// </summary>
public class SubscriptionBillingServiceTests
{
    private const string UserReference = "demouser@microsoft.com";
    private const string FamilyHandle = "eshop-subscribe";
    private const string FamilyPathSegment = "handle:eshop-subscribe";

    private readonly IMaxioBillingClient _client = Substitute.For<IMaxioBillingClient>();
    private readonly ISubscriberResolver _resolver = Substitute.For<ISubscriberResolver>();

    public SubscriptionBillingServiceTests()
    {
        _resolver.ResolveAsync(UserReference, Arg.Any<CancellationToken>())
            .Returns(new Subscriber
            {
                Reference = UserReference,
                Email = UserReference,
                FirstName = "demouser",
                LastName = "demouser"
            });
    }

    private SubscriptionBillingService CreateService(string? familyHandle = FamilyHandle) =>
        new(
            _client,
            _resolver,
            Options.Create(new MaxioOptions { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = familyHandle }),
            NullLogger<SubscriptionBillingService>.Instance);

    private static MaxioProduct Plan(long id, string handle, string name, DateTimeOffset? archivedAt = null) => new()
    {
        Id = id,
        Handle = handle,
        Name = name,
        PriceInCents = 29900,
        Interval = 1,
        IntervalUnit = "month",
        ArchivedAt = archivedAt
    };

    private static MaxioCustomer Customer(long id) => new()
    {
        Id = id,
        Reference = UserReference,
        Email = UserReference
    };

    private static MaxioSubscription Subscription(long id, string planHandle, string state, DateTimeOffset? nextBilling = null) => new()
    {
        Id = id,
        State = state,
        ProductPriceInCents = 29900,
        CurrentPeriodEndsAt = nextBilling ?? new DateTimeOffset(2027, 1, 22, 0, 0, 0, TimeSpan.Zero),
        Currency = "USD",
        Product = new MaxioProduct
        {
            Id = 7126957,
            Handle = planHandle,
            Name = "Pro Plan",
            PriceInCents = 29900,
            Interval = 1,
            IntervalUnit = "month"
        }
    };

    private void ArrangeNewSubscriber(long customerId = 100)
    {
        _client.ListProductsForFamilyAsync(FamilyPathSegment, Arg.Any<CancellationToken>())
            .Returns(new List<MaxioProduct> { Plan(7126957, "eshop-pro", "Pro Plan") });
        _client.FindCustomerByReferenceAsync(UserReference, Arg.Any<CancellationToken>())
            .Returns((MaxioCustomer?)null);
        _client.CreateCustomerAsync(Arg.Any<NewMaxioCustomer>(), Arg.Any<CancellationToken>())
            .Returns(Customer(customerId));
        _client.ListCustomerSubscriptionsAsync(customerId, Arg.Any<CancellationToken>())
            .Returns(new List<MaxioSubscription>());
        _client.CreateSubscriptionAsync(Arg.Any<NewMaxioSubscription>(), Arg.Any<CancellationToken>())
            .Returns(Subscription(500, "eshop-pro", "active"));
    }

    [Fact]
    public async Task GetPlans_FiltersArchivedPlansAndMapsFields()
    {
        _client.ListProductsForFamilyAsync(FamilyPathSegment, Arg.Any<CancellationToken>())
            .Returns(new List<MaxioProduct>
            {
                Plan(1, "eshop-pro", "Pro Plan"),
                Plan(2, "basic-plan", "Basic Plan"),
                Plan(3, "retired", "Retired Plan", archivedAt: DateTimeOffset.UtcNow)
            });

        var plans = await CreateService().GetPlansAsync();

        await _client.Received(1).ListProductsForFamilyAsync(FamilyPathSegment, Arg.Any<CancellationToken>());
        Assert.Equal(2, plans.Count);
        Assert.DoesNotContain(plans, p => p.Handle == "retired");

        var pro = Assert.Single(plans, p => p.Handle == "eshop-pro");
        Assert.Equal("Pro Plan", pro.Name);
        Assert.Equal(29900, pro.PriceInCents);
        Assert.Equal(1, pro.Interval);
        Assert.Equal("month", pro.IntervalUnit);
    }

    [Fact]
    public async Task GetPlans_WithoutConfiguredFamilyHandle_ThrowsConfigurationException()
    {
        await Assert.ThrowsAsync<MaxioConfigurationException>(() => CreateService(familyHandle: null).GetPlansAsync());
    }

    [Fact]
    public async Task Subscribe_CreatesCustomerAndSubscription_ForNewUser()
    {
        ArrangeNewSubscriber();
        NewMaxioCustomer? capturedCustomer = null;
        _client.CreateCustomerAsync(Arg.Do<NewMaxioCustomer>(c => capturedCustomer = c), Arg.Any<CancellationToken>())
            .Returns(Customer(100));

        var result = await CreateService().SubscribeAsync(UserReference, "eshop-pro");

        Assert.True(result.IsNewSubscription);
        Assert.Equal(100, result.CustomerId);
        Assert.Equal(UserReference, result.Subscriber.Reference);

        Assert.NotNull(capturedCustomer);
        Assert.Equal(UserReference, capturedCustomer!.Reference);
        Assert.Equal(UserReference, capturedCustomer.Email);
        Assert.Equal("demouser", capturedCustomer.FirstName);
        Assert.Equal("demouser", capturedCustomer.LastName);

        await _client.Received(1).CreateSubscriptionAsync(
            Arg.Is<NewMaxioSubscription>(s => s.CustomerId == 100 && s.ProductHandle == "eshop-pro"),
            Arg.Any<CancellationToken>());

        Assert.Equal("active", result.Subscription.State);
        Assert.Equal("eshop-pro", result.Subscription.PlanHandle);
        Assert.Equal(29900, result.Subscription.PriceInCents);
        Assert.Equal(new DateTimeOffset(2027, 1, 22, 0, 0, 0, TimeSpan.Zero), result.Subscription.NextBillingDate);
    }

    [Fact]
    public async Task Subscribe_DoesNotCreateCustomer_WhenCustomerAlreadyExists()
    {
        _client.ListProductsForFamilyAsync(FamilyPathSegment, Arg.Any<CancellationToken>())
            .Returns(new List<MaxioProduct> { Plan(7126957, "eshop-pro", "Pro Plan") });
        _client.FindCustomerByReferenceAsync(UserReference, Arg.Any<CancellationToken>())
            .Returns(Customer(100));
        _client.ListCustomerSubscriptionsAsync(100, Arg.Any<CancellationToken>())
            .Returns(new List<MaxioSubscription>());
        _client.CreateSubscriptionAsync(Arg.Any<NewMaxioSubscription>(), Arg.Any<CancellationToken>())
            .Returns(Subscription(500, "eshop-pro", "active"));

        var result = await CreateService().SubscribeAsync(UserReference, "eshop-pro");

        await _client.DidNotReceive().CreateCustomerAsync(Arg.Any<NewMaxioCustomer>(), Arg.Any<CancellationToken>());
        Assert.True(result.IsNewSubscription);
        Assert.Equal(100, result.CustomerId);
    }

    [Theory]
    [InlineData("active")]
    [InlineData("trialing")]
    [InlineData("pending")]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    [InlineData("suspended")]
    public async Task Subscribe_ReturnsExistingSubscription_WhenPlanAlreadyHeldInLiveState(string state)
    {
        _client.ListProductsForFamilyAsync(FamilyPathSegment, Arg.Any<CancellationToken>())
            .Returns(new List<MaxioProduct> { Plan(7126957, "eshop-pro", "Pro Plan") });
        _client.FindCustomerByReferenceAsync(UserReference, Arg.Any<CancellationToken>())
            .Returns(Customer(100));
        _client.ListCustomerSubscriptionsAsync(100, Arg.Any<CancellationToken>())
            .Returns(new List<MaxioSubscription> { Subscription(500, "eshop-pro", state) });

        var result = await CreateService().SubscribeAsync(UserReference, "eshop-pro");

        Assert.False(result.IsNewSubscription);
        Assert.Equal(500, result.Subscription.Id);
        await _client.DidNotReceive().CreateSubscriptionAsync(Arg.Any<NewMaxioSubscription>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("canceled")]
    [InlineData("expired")]
    [InlineData("failed_to_create")]
    [InlineData("trial_ended")]
    public async Task Subscribe_CreatesNewSubscription_WhenExistingOneIsEndOfLife(string state)
    {
        ArrangeNewSubscriber();
        _client.ListCustomerSubscriptionsAsync(100, Arg.Any<CancellationToken>())
            .Returns(new List<MaxioSubscription> { Subscription(400, "eshop-pro", state) });

        var result = await CreateService().SubscribeAsync(UserReference, "eshop-pro");

        Assert.True(result.IsNewSubscription);
        Assert.Equal(500, result.Subscription.Id);
        await _client.Received(1).CreateSubscriptionAsync(Arg.Any<NewMaxioSubscription>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Subscribe_DoesNotMatchSubscriptionsForOtherPlans()
    {
        ArrangeNewSubscriber();
        _client.ListCustomerSubscriptionsAsync(100, Arg.Any<CancellationToken>())
            .Returns(new List<MaxioSubscription> { Subscription(400, "basic-plan", "active") });

        var result = await CreateService().SubscribeAsync(UserReference, "eshop-pro");

        Assert.True(result.IsNewSubscription);
        await _client.Received(1).CreateSubscriptionAsync(Arg.Any<NewMaxioSubscription>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Subscribe_UnknownPlan_Throws404WithoutCreatingAnything()
    {
        _client.ListProductsForFamilyAsync(FamilyPathSegment, Arg.Any<CancellationToken>())
            .Returns(new List<MaxioProduct> { Plan(7130994, "basic-plan", "Basic Plan") });

        var exception = await Assert.ThrowsAsync<MaxioBillingException>(
            () => CreateService().SubscribeAsync(UserReference, "eshop-pro"));

        Assert.Equal(404, exception.StatusCode);
        await _client.DidNotReceive().CreateCustomerAsync(Arg.Any<NewMaxioCustomer>(), Arg.Any<CancellationToken>());
        await _client.DidNotReceive().CreateSubscriptionAsync(Arg.Any<NewMaxioSubscription>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Subscribe_ArchivedPlan_IsRejected()
    {
        _client.ListProductsForFamilyAsync(FamilyPathSegment, Arg.Any<CancellationToken>())
            .Returns(new List<MaxioProduct> { Plan(7126957, "eshop-pro", "Pro Plan", archivedAt: DateTimeOffset.UtcNow) });

        var exception = await Assert.ThrowsAsync<MaxioBillingException>(
            () => CreateService().SubscribeAsync(UserReference, "eshop-pro"));

        Assert.Equal(404, exception.StatusCode);
    }

    [Fact]
    public async Task Subscribe_RecoversWhenCustomerCreationLosesRace()
    {
        _client.ListProductsForFamilyAsync(FamilyPathSegment, Arg.Any<CancellationToken>())
            .Returns(new List<MaxioProduct> { Plan(7126957, "eshop-pro", "Pro Plan") });

        // First lookup misses; the concurrent create then wins; the retry lookup finds it.
        var lookupCount = 0;
        _client.FindCustomerByReferenceAsync(UserReference, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                lookupCount++;
                return lookupCount == 1 ? null! : Customer(100);
            });
        _client.CreateCustomerAsync(Arg.Any<NewMaxioCustomer>(), Arg.Any<CancellationToken>())
            .Returns<Task<MaxioCustomer>>(_ => throw new MaxioBillingException("Reference: has already been taken.", 422));
        _client.ListCustomerSubscriptionsAsync(100, Arg.Any<CancellationToken>())
            .Returns(new List<MaxioSubscription>());
        _client.CreateSubscriptionAsync(Arg.Any<NewMaxioSubscription>(), Arg.Any<CancellationToken>())
            .Returns(Subscription(500, "eshop-pro", "active"));

        var result = await CreateService().SubscribeAsync(UserReference, "eshop-pro");

        Assert.True(result.IsNewSubscription);
        Assert.Equal(100, result.CustomerId);
        await _client.Received(1).CreateCustomerAsync(Arg.Any<NewMaxioCustomer>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Subscribe_WithoutEmailOnFile_ThrowsConfigurationException()
    {
        _client.ListProductsForFamilyAsync(FamilyPathSegment, Arg.Any<CancellationToken>())
            .Returns(new List<MaxioProduct> { Plan(7126957, "eshop-pro", "Pro Plan") });
        _client.FindCustomerByReferenceAsync(UserReference, Arg.Any<CancellationToken>())
            .Returns((MaxioCustomer?)null);
        _resolver.ResolveAsync(UserReference, Arg.Any<CancellationToken>())
            .Returns(new Subscriber { Reference = UserReference, Email = null, FirstName = "a", LastName = "b" });

        await Assert.ThrowsAsync<MaxioConfigurationException>(
            () => CreateService().SubscribeAsync(UserReference, "eshop-pro"));

        await _client.DidNotReceive().CreateCustomerAsync(Arg.Any<NewMaxioCustomer>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetSubscriptions_ReturnsEmpty_WhenUserHasNoCustomer()
    {
        _client.FindCustomerByReferenceAsync(UserReference, Arg.Any<CancellationToken>())
            .Returns((MaxioCustomer?)null);

        var subscriptions = await CreateService().GetSubscriptionsAsync(UserReference);

        Assert.Empty(subscriptions);
        await _client.DidNotReceive().ListCustomerSubscriptionsAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetSubscriptions_MapsPlanPriceStateAndNextBillingDate()
    {
        var nextBilling = new DateTimeOffset(2027, 3, 1, 12, 0, 0, TimeSpan.Zero);
        _client.FindCustomerByReferenceAsync(UserReference, Arg.Any<CancellationToken>())
            .Returns(Customer(100));
        _client.ListCustomerSubscriptionsAsync(100, Arg.Any<CancellationToken>())
            .Returns(new List<MaxioSubscription>
            {
                Subscription(500, "eshop-pro", "active", nextBilling),
                Subscription(501, "basic-plan", "canceled", nextBilling)
            });

        var subscriptions = await CreateService().GetSubscriptionsAsync(UserReference);

        Assert.Equal(2, subscriptions.Count);
        var pro = subscriptions[0];
        Assert.Equal(500, pro.Id);
        Assert.Equal("active", pro.State);
        Assert.Equal("Pro Plan", pro.PlanName);
        Assert.Equal("eshop-pro", pro.PlanHandle);
        Assert.Equal(29900, pro.PriceInCents);
        Assert.Equal(nextBilling, pro.NextBillingDate);
        Assert.Equal("USD", pro.Currency);
        Assert.Equal("canceled", subscriptions[1].State);
    }

    [Fact]
    public async Task Subscribe_RejectsEmptyProductHandle()
    {
        await Assert.ThrowsAsync<ArgumentException>(
            () => CreateService().SubscribeAsync(UserReference, " "));
    }
}
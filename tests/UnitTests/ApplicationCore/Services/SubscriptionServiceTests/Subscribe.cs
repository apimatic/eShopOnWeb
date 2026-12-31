using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class Subscribe
{
    private readonly InMemoryBillingGateway _billing = new();
    private readonly Subscriber _shopper = new("shopper@example.com", "shopper@example.com", "shopper", "eShopOnWeb");

    private SubscriptionService NewService() =>
        new(_billing, new SubscriberLock(), Substitute.For<IAppLogger<SubscriptionService>>())
        {
            SettleDelay = TimeSpan.Zero
        };

    [Fact]
    public async Task CreatesOneCustomerAndOneSubscription()
    {
        var result = await NewService().SubscribeAsync(_shopper, "pro", default);

        Assert.True(result.Created);
        Assert.Equal("pro", result.Subscription.PlanHandle);
        Assert.Equal(_shopper.Reference, Assert.Single(_billing.Customers).Reference);
        Assert.Equal("shopper@example.com:pro:1", Assert.Single(_billing.Subscriptions).Reference);
    }

    [Fact]
    public async Task ReturnsTheExistingSubscriptionWhenRepeated()
    {
        var service = NewService();
        var first = await service.SubscribeAsync(_shopper, "pro", default);

        var second = await service.SubscribeAsync(_shopper, "PRO", default);

        Assert.False(second.Created);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task AllowsEachPlanOnce()
    {
        var service = NewService();

        await service.SubscribeAsync(_shopper, "pro", default);
        var basic = await service.SubscribeAsync(_shopper, "basic", default);

        Assert.True(basic.Created);
        Assert.Equal(2, _billing.Subscriptions.Count);
    }

    [Fact]
    public async Task CreatesOnceForSimultaneousRequests()
    {
        var service = NewService();

        var results = await Task.WhenAll(Enumerable.Range(0, 10)
            .Select(_ => service.SubscribeAsync(_shopper, "pro", default)));

        Assert.Single(results, r => r.Created);
        Assert.Single(_billing.Customers);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task CreatesOnceForSimultaneousRequestsAcrossInstances()
    {
        // Separate services have separate locks, so only the unique references protect these.
        var results = await Task.WhenAll(Enumerable.Range(0, 10)
            .Select(_ => NewService().SubscribeAsync(_shopper, "pro", default)));

        Assert.Single(results, r => r.Created);
        Assert.Single(results.Select(r => r.Subscription.Id).Distinct());
        Assert.Single(_billing.Customers);
        Assert.Single(_billing.Subscriptions);
    }

    [Theory]
    [InlineData("canceled")]
    [InlineData("expired")]
    [InlineData("trial_ended")]
    public async Task CreatesANewSubscriptionAfterThePreviousOneEnded(string state)
    {
        var service = NewService();
        await service.SubscribeAsync(_shopper, "pro", default);
        _billing.Subscriptions[0] = _billing.Subscriptions[0] with { State = state };

        var again = await service.SubscribeAsync(_shopper, "pro", default);

        Assert.True(again.Created);
        Assert.Equal("shopper@example.com:pro:2", again.Subscription.Reference);
    }

    [Theory]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    [InlineData("some_future_state")]
    public async Task DoesNotOpenASecondSubscriptionBesideAnUnendedOne(string state)
    {
        var service = NewService();
        await service.SubscribeAsync(_shopper, "pro", default);
        _billing.Subscriptions[0] = _billing.Subscriptions[0] with { State = state };

        var again = await service.SubscribeAsync(_shopper, "pro", default);

        Assert.False(again.Created);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task RejectsAPlanOutsideTheCatalog()
    {
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(
            () => NewService().SubscribeAsync(_shopper, "not-offered", default));

        Assert.Empty(_billing.Customers);
    }

    [Fact]
    public async Task RejectsAPlanThatNeedsACard()
    {
        await Assert.ThrowsAsync<PaymentMethodRequiredException>(
            () => NewService().SubscribeAsync(_shopper, "card-only", default));

        Assert.Empty(_billing.Customers);
    }

    [Fact]
    public async Task ReadsBackASignupWhoseResponseWasLost()
    {
        _billing.FailNextSignupAfterWrite = new BillingUnavailableException("timed out");

        var result = await NewService().SubscribeAsync(_shopper, "pro", default);

        Assert.True(result.Created);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task CanBeRetriedAfterASignupThatNeverArrived()
    {
        var service = NewService();
        _billing.FailNextSignupBeforeWrite = new BillingUnavailableException("unreachable");

        await Assert.ThrowsAsync<BillingUnavailableException>(() => service.SubscribeAsync(_shopper, "pro", default));
        var retry = await service.SubscribeAsync(_shopper, "pro", default);

        Assert.True(retry.Created);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task ReportsARefusedSignup()
    {
        _billing.FailNextSignupBeforeWrite = new BillingRequestRejectedException(new[] { "No." });

        var error = await Assert.ThrowsAsync<BillingRequestRejectedException>(
            () => NewService().SubscribeAsync(_shopper, "pro", default));

        Assert.Equal("No.", Assert.Single(error.Errors));
    }

    [Fact]
    public async Task WaitsForAPendingSubscriptionToSettle()
    {
        _billing.NewSubscriptionState = "pending";
        var service = NewService();
        await service.SubscribeAsync(_shopper, "pro", default);
        _billing.AfterList = () => _billing.Subscriptions[0] = _billing.Subscriptions[0] with { State = "active" };

        var again = await service.SubscribeAsync(_shopper, "pro", default);

        Assert.False(again.Created);
        Assert.Equal("active", again.Subscription.State);
    }

    [Fact]
    public async Task WaitsForTheBillingDateOfASubscriptionJustCreatedElsewhere()
    {
        var service = NewService();
        await service.SubscribeAsync(_shopper, "pro", default);
        var billingDate = DateTimeOffset.UtcNow.AddMonths(1);
        _billing.AfterList = () => _billing.Subscriptions[0] = _billing.Subscriptions[0] with { NextBillingAt = billingDate };

        var again = await service.SubscribeAsync(_shopper, "pro", default);

        Assert.Equal(billingDate, again.Subscription.NextBillingAt);
    }

    [Fact]
    public async Task ListingDoesNotCreateABillingCustomer()
    {
        var subscriptions = await NewService().ListSubscriptionsAsync(_shopper, default);

        Assert.Empty(subscriptions);
        Assert.Empty(_billing.Customers);
    }
}

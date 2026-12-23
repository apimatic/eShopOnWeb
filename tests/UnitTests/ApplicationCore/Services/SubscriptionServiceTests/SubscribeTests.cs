using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class SubscribeTests
{
    private readonly FakeBillingGateway _billing = new();
    private readonly Subscriber _shopper = Subscriber.FromAccount("Demo.User@example.com", null);
    private readonly SubscriptionService _service;

    public SubscribeTests()
    {
        _service = new SubscriptionService(_billing, new KeyedLock(), Substitute.For<IAppLogger<SubscriptionService>>());
    }

    [Fact]
    public async Task CreatesCustomerAndSubscriptionForNewShopper()
    {
        var result = await _service.SubscribeAsync(_shopper, "pro");

        Assert.True(result.Created);
        Assert.Equal("pro", result.Subscription.PlanHandle);
        Assert.Equal("demo.user@example.com", Assert.Single(_billing.Customers).Key);
        Assert.Equal("demo.user@example.com:pro:0", Assert.Single(_billing.Subscriptions).Reference);
    }

    [Fact]
    public async Task ConcurrentRequestsCreateOneCustomerAndOneSubscription()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => _service.SubscribeAsync(_shopper, "pro")));

        Assert.Equal(1, _billing.CustomerCreates);
        Assert.Equal(1, _billing.SubscriptionCreates);
        Assert.Single(results, r => r.Created);
        Assert.Single(results.Select(r => r.Subscription.Id).Distinct());
    }

    [Theory]
    [InlineData("canceled", true)]
    [InlineData("expired", true)]
    [InlineData("trial_ended", true)]
    [InlineData("failed_to_create", true)]
    [InlineData("past_due", false)]
    [InlineData("on_hold", false)]
    [InlineData("awaiting_signup", false)]
    [InlineData("some_future_state", false)]
    public async Task SubscribesAgainOnlyOnceThePreviousSubscriptionHasEnded(string state, bool expectNew)
    {
        var first = await _service.SubscribeAsync(_shopper, "pro");
        _billing.SetState(first.Subscription.Id, state);

        var second = await _service.SubscribeAsync(_shopper, "pro");

        Assert.Equal(expectNew, second.Created);
        Assert.Equal(expectNew, second.Subscription.Id != first.Subscription.Id);
    }

    [Fact]
    public async Task HoldingOnePlanDoesNotBlockAnother()
    {
        await _service.SubscribeAsync(_shopper, "pro");

        var basic = await _service.SubscribeAsync(_shopper, "basic");

        Assert.True(basic.Created);
        Assert.Equal(2, _billing.SubscriptionCreates);
    }

    [Fact]
    public async Task ReturnsTheSubscriptionWhenTheCreateResponseWasLost()
    {
        _billing.FailAfterCreatingSubscription = new BillingUnavailableException("timed out");

        var result = await _service.SubscribeAsync(_shopper, "pro");

        Assert.False(result.Created);
        Assert.Equal(Assert.Single(_billing.Subscriptions).Subscription.Id, result.Subscription.Id);
    }

    [Fact]
    public async Task ReturnsTheOtherSubscriptionWhenAnotherProcessWins()
    {
        _billing.FailAfterCreatingSubscription = new BillingRejectedException(new[] { "Reference: must be unique" });

        var result = await _service.SubscribeAsync(_shopper, "pro");

        Assert.False(result.Created);
    }

    [Fact]
    public async Task ReportsARefusalWhenNothingWasCreated()
    {
        _billing.RefuseSubscription = new BillingRejectedException(new[] { "No payment method was on file" });

        var exception = await Assert.ThrowsAsync<BillingRejectedException>(() => _service.SubscribeAsync(_shopper, "pro"));

        Assert.Equal("No payment method was on file", exception.Message);
    }

    [Fact]
    public async Task UsesTheCustomerAnotherProcessCreated()
    {
        _billing.LoseCustomerRace = true;

        var result = await _service.SubscribeAsync(_shopper, "pro");

        Assert.True(result.Created);
        Assert.Equal(0, _billing.CustomerCreates);
    }

    [Fact]
    public async Task RefusesAPlanOutsideTheCatalogWithoutTouchingBilling()
    {
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() => _service.SubscribeAsync(_shopper, "enterprise"));

        Assert.Empty(_billing.Customers);
    }

    [Fact]
    public async Task ListingDoesNotCreateACustomer()
    {
        var subscriptions = await _service.ListSubscriptionsAsync(_shopper);

        Assert.Empty(subscriptions);
        Assert.Empty(_billing.Customers);
    }

    [Fact]
    public async Task ListsPlansCheapestFirst()
    {
        var plans = await _service.ListPlansAsync();

        Assert.Equal(new[] { "basic", "pro" }, plans.Select(p => p.Handle));
    }
}

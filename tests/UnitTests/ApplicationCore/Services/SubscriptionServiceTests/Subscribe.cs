using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class Subscribe
{
    private readonly FakeBillingGateway _billing = new();
    private readonly Subscriber _subscriber = Subscriber.ForUser("Shopper@Example.com");
    private readonly SubscriptionService _service;

    public Subscribe()
    {
        _service = new SubscriptionService(_billing, new SubscriberLock(), Substitute.For<IAppLogger<SubscriptionService>>());
    }

    [Fact]
    public async Task CreatesCustomerAndSubscriptionForNewSubscriber()
    {
        var result = await _service.SubscribeAsync(_subscriber, "pro");

        Assert.True(result.Created);
        Assert.Equal("pro", result.Subscription.PlanHandle);
        Assert.Equal("eshop:shopper@example.com", Assert.Single(_billing.Customers).Reference);
        Assert.Equal("eshop:shopper@example.com:family:0", result.Subscription.Reference);
    }

    [Fact]
    public async Task ReturnsExistingSubscriptionWhenRepeated()
    {
        var first = await _service.SubscribeAsync(_subscriber, "pro");
        var second = await _service.SubscribeAsync(_subscriber, "PRO");

        Assert.False(second.Created);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task CreatesOnlyOnceUnderConcurrentRequests()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 10)
            .Select(_ => Task.Run(() => _service.SubscribeAsync(_subscriber, "pro"))));

        Assert.Single(_billing.Customers);
        Assert.Single(_billing.Subscriptions);
        Assert.Single(results, r => r.Created);
    }

    [Fact]
    public async Task RefusesAnotherPlanWhileSubscribed()
    {
        await _service.SubscribeAsync(_subscriber, "pro");

        await Assert.ThrowsAsync<SubscriptionConflictException>(() => _service.SubscribeAsync(_subscriber, "basic"));
        Assert.Single(_billing.Subscriptions);
    }

    [Theory]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    [InlineData("some_future_state")]
    public async Task TreatsUnendedStatesAsSubscribed(string state)
    {
        var first = await _service.SubscribeAsync(_subscriber, "pro");
        _billing.SetState(first.Subscription.Id, state);

        var second = await _service.SubscribeAsync(_subscriber, "pro");

        Assert.False(second.Created);
    }

    [Fact]
    public async Task CreatesAgainAfterCancellation()
    {
        var first = await _service.SubscribeAsync(_subscriber, "pro");
        _billing.SetState(first.Subscription.Id, "canceled");

        var second = await _service.SubscribeAsync(_subscriber, "basic");

        Assert.True(second.Created);
        Assert.Equal("eshop:shopper@example.com:family:1", second.Subscription.Reference);
    }

    [Fact]
    public async Task ReturnsWinnerWhenAnotherInstanceCreatesFirst()
    {
        _billing.BeforeCreateSubscription = s =>
        {
            _billing.BeforeCreateSubscription = null;
            _billing.Store(s.CustomerId, s.PlanHandle, s.Reference);
        };

        var result = await _service.SubscribeAsync(_subscriber, "pro");

        Assert.False(result.Created);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task ReportsConflictWhenAnotherInstanceTakesAnotherPlanFirst()
    {
        _billing.BeforeCreateSubscription = s =>
        {
            _billing.BeforeCreateSubscription = null;
            _billing.Store(s.CustomerId, "basic", s.Reference);
        };

        await Assert.ThrowsAsync<SubscriptionConflictException>(() => _service.SubscribeAsync(_subscriber, "pro"));
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task RecoversWhenTheCreateResponseIsLost()
    {
        _billing.LoseCreateResponse = true;

        var result = await _service.SubscribeAsync(_subscriber, "pro");

        Assert.True(result.Created);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task RejectsUnknownPlanWithoutCreatingAnything()
    {
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() => _service.SubscribeAsync(_subscriber, "nope"));
        Assert.Empty(_billing.Customers);
    }

    [Fact]
    public async Task RejectsPlanThatNeedsAPaymentMethod()
    {
        await Assert.ThrowsAsync<BillingRejectedException>(() => _service.SubscribeAsync(_subscriber, "card-only"));
        Assert.Empty(_billing.Subscriptions);
    }

    [Fact]
    public async Task ListingDoesNotCreateACustomer()
    {
        Assert.Empty(await _service.ListSubscriptionsAsync(_subscriber));
        Assert.Empty(_billing.Customers);
    }
}

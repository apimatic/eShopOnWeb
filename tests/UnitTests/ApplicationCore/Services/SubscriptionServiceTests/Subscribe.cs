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
    private readonly Subscriber _subscriber = new("user@example.com", "user@example.com", "User", "Shopper");
    private readonly SubscriptionService _service;

    public Subscribe()
    {
        _service = new SubscriptionService(_billing, new KeyedAsyncLock(), Substitute.For<IAppLogger<SubscriptionService>>());
    }

    [Fact]
    public async Task CreatesOneCustomerAndSubscriptionUnderConcurrentCalls()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 20)
            .Select(_ => Task.Run(() => _service.SubscribeAsync(_subscriber, "pro"))));

        Assert.Single(_billing.Customers);
        Assert.Single(_billing.Subscriptions);
        Assert.Single(results, r => !r.AlreadySubscribed);
    }

    [Theory]
    [InlineData("trialing")]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    [InlineData("unpaid")]
    public async Task DoesNotCreateASecondSubscriptionWhileOneCanStillBill(string state)
    {
        var first = await _service.SubscribeAsync(_subscriber, "pro");
        _billing.SetState(first.Subscription.Id, state);

        var second = await _service.SubscribeAsync(_subscriber, "pro");

        Assert.True(second.AlreadySubscribed);
        Assert.Single(_billing.Subscriptions);
    }

    [Theory]
    [InlineData("canceled")]
    [InlineData("expired")]
    public async Task ResubscribesWithANewReferenceAfterTheSubscriptionEnded(string state)
    {
        var first = await _service.SubscribeAsync(_subscriber, "pro");
        _billing.SetState(first.Subscription.Id, state);

        var second = await _service.SubscribeAsync(_subscriber, "pro");

        Assert.False(second.AlreadySubscribed);
        Assert.Equal("user@example.com:pro:2", second.Subscription.Reference);
    }

    [Fact]
    public async Task AllowsADifferentPlan()
    {
        await _service.SubscribeAsync(_subscriber, "pro");
        var basic = await _service.SubscribeAsync(_subscriber, "basic");

        Assert.False(basic.AlreadySubscribed);
        Assert.Single(_billing.Customers);
        Assert.Equal(2, _billing.Subscriptions.Count);
    }

    [Fact]
    public async Task ReturnsTheSubscriptionWhenTheCreateResponseIsLost()
    {
        _billing.LoseNextSubscriptionResponse = true;

        var result = await _service.SubscribeAsync(_subscriber, "pro");

        Assert.True(result.AlreadySubscribed);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task ReturnsTheWinnerWhenAnotherInstanceCreatedItFirst()
    {
        var winner = await _service.SubscribeAsync(_subscriber, "pro");
        _billing.StaleList = true;

        var loser = await _service.SubscribeAsync(_subscriber, "pro");

        Assert.True(loser.AlreadySubscribed);
        Assert.Equal(winner.Subscription.Id, loser.Subscription.Id);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task RejectsAnUnknownPlanWithoutCreatingAnything()
    {
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() => _service.SubscribeAsync(_subscriber, "nope"));

        Assert.Empty(_billing.Customers);
    }

    [Fact]
    public async Task RejectsAPlanThatNeedsACardWithoutCreatingAnything()
    {
        await Assert.ThrowsAsync<BillingValidationException>(() => _service.SubscribeAsync(_subscriber, "card-only"));

        Assert.Empty(_billing.Customers);
    }
}

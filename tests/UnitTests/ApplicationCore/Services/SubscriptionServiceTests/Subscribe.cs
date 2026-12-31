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
    private readonly Subscriber _shopper = Subscriber.FromAccount("shopper@example.com", "shopper@example.com");

    private SubscriptionService NewService(SubscriberLocks? locks = null) =>
        new(_billing, locks ?? new SubscriberLocks(), Substitute.For<IAppLogger<SubscriptionService>>());

    private Task<SubscribeResult> SubscribeAsync(string plan = "pro") =>
        NewService().SubscribeAsync(_shopper, plan, CancellationToken.None);

    [Fact]
    public async Task CreatesCustomerAndSubscriptionWithStableReferences()
    {
        var result = await SubscribeAsync();

        Assert.False(result.AlreadySubscribed);
        Assert.Equal("shopper@example.com", Assert.Single(_billing.Customers).Reference);
        Assert.Equal("shopper@example.com:pro:1", Assert.Single(_billing.Subscriptions).Reference);
    }

    [Fact]
    public async Task ConcurrentRequestsCreateOneCustomerAndOneSubscription()
    {
        var locks = new SubscriberLocks();

        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ =>
            NewService(locks).SubscribeAsync(_shopper, "pro", CancellationToken.None)));

        Assert.Single(_billing.Customers);
        Assert.Single(_billing.Subscriptions);
        Assert.Single(results, r => !r.AlreadySubscribed);
    }

    [Fact]
    public async Task ConcurrentInstancesThatShareNoLockStillCreateOnlyOne()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => SubscribeAsync()));

        Assert.Single(_billing.Customers);
        Assert.Single(_billing.Subscriptions);
        Assert.Single(results.Select(r => r.Subscription.Id).Distinct());
    }

    [Fact]
    public async Task ReturnsTheWinnerWhenAnotherInstanceTakesTheReference()
    {
        _billing.BeforeCreate = reference =>
        {
            _billing.BeforeCreate = null;
            _billing.Add(1, "pro", reference, "active");
        };

        var result = await SubscribeAsync();

        Assert.True(result.AlreadySubscribed);
        Assert.Single(_billing.Subscriptions);
    }

    [Theory]
    [InlineData("active")]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    [InlineData("some_future_state")]
    public async Task DoesNotAddToAPlanThatIsStillHeld(string state)
    {
        await SubscribeAsync();
        _billing.Subscriptions[0] = _billing.Subscriptions[0] with { State = state };

        var result = await SubscribeAsync();

        Assert.True(result.AlreadySubscribed);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task ResubscribesUnderANewReferenceAfterCancellation()
    {
        await SubscribeAsync();
        _billing.Subscriptions[0] = _billing.Subscriptions[0] with { State = "canceled" };

        var result = await SubscribeAsync();

        Assert.False(result.AlreadySubscribed);
        Assert.Equal("shopper@example.com:pro:2", result.Subscription.Reference);
    }

    [Fact]
    public async Task AllowsADifferentPlanAlongside()
    {
        await SubscribeAsync("pro");
        var result = await SubscribeAsync("basic");

        Assert.False(result.AlreadySubscribed);
        Assert.Equal(2, _billing.Subscriptions.Count);
        Assert.Single(_billing.Customers);
    }

    [Fact]
    public async Task ReportsSuccessWhenTheResponseToACreateIsLost()
    {
        _billing.FailAfterCreate = new BillingUnavailableException("timeout", outcomeUnknown: true);

        var result = await SubscribeAsync();

        Assert.False(result.AlreadySubscribed);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task RejectsAPlanOutsideTheCatalogWithoutTouchingCustomers()
    {
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() => SubscribeAsync("nope"));

        Assert.Empty(_billing.Customers);
    }

    [Fact]
    public async Task RejectsAPlanThatNeedsAPaymentMethod()
    {
        await Assert.ThrowsAsync<BillingRejectedException>(() => SubscribeAsync("card-only"));

        Assert.Empty(_billing.Subscriptions);
    }
}

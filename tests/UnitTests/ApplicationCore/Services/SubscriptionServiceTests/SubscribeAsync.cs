using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class SubscribeAsync
{
    private readonly FakeBillingGateway _billing = new();
    private readonly Subscriber _shopper = new("shopper@example.com", "shopper@example.com");

    private SubscriptionService Service() => new(_billing,
        Substitute.For<IAppLogger<SubscriptionService>>(), new[] { TimeSpan.Zero, TimeSpan.Zero });

    [Fact]
    public async Task CreatesCustomerAndSubscriptionOnce()
    {
        var first = await Service().SubscribeAsync(_shopper, "pro");
        var second = await Service().SubscribeAsync(_shopper, "pro");

        Assert.True(first.Created);
        Assert.False(second.Created);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
        Assert.Single(_billing.Customers);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task CreatesOnlyOneSubscriptionForConcurrentRequests()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 10)
            .Select(_ => Task.Run(() => Service().SubscribeAsync(_shopper, "pro"))));

        Assert.Single(results, r => r.Created);
        Assert.Single(_billing.Customers);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task UsesANewReferenceAfterCancellation()
    {
        var first = await Service().SubscribeAsync(_shopper, "pro");
        _billing.Subscriptions[0] = _billing.Subscriptions[0] with { State = "canceled" };

        var second = await Service().SubscribeAsync(_shopper, "pro");

        Assert.True(second.Created);
        Assert.EndsWith(":pro:1", first.Subscription.Reference);
        Assert.EndsWith(":pro:2", second.Subscription.Reference);
    }

    [Theory]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    [InlineData("trialing")]
    public async Task TreatsAnyUnendedStateAsSubscribed(string state)
    {
        await Service().SubscribeAsync(_shopper, "pro");
        _billing.Subscriptions[0] = _billing.Subscriptions[0] with { State = state };

        var result = await Service().SubscribeAsync(_shopper, "pro");

        Assert.False(result.Created);
    }

    [Theory]
    [InlineData(BillingError.Unavailable)]
    [InlineData(BillingError.UnexpectedResponse)]
    [InlineData(BillingError.Conflict)]
    public async Task RecoversTheSubscriptionWhenTheResponseIsLost(BillingError error)
    {
        _billing.FailAfterCreate = new BillingException(error, "lost");

        var result = await Service().SubscribeAsync(_shopper, "pro");

        Assert.Equal(_billing.Subscriptions.Single().Id, result.Subscription.Id);
    }

    [Fact]
    public async Task SurfacesTheFailureWhenNothingWasCreated()
    {
        _billing.FailBeforeCreate = new BillingException(BillingError.Unavailable, "down");

        var ex = await Assert.ThrowsAsync<BillingException>(() => Service().SubscribeAsync(_shopper, "pro"));

        Assert.Equal(BillingError.Unavailable, ex.Error);
        Assert.Empty(_billing.Subscriptions);
    }

    [Fact]
    public async Task DoesNotLookForARejectedSubscription()
    {
        _billing.FailBeforeCreate = new BillingException(BillingError.Rejected, "no");

        await Assert.ThrowsAsync<BillingException>(() => Service().SubscribeAsync(_shopper, "pro"));

        Assert.Equal(0, _billing.Lookups);
    }

    [Theory]
    [InlineData("missing", BillingError.PlanNotFound)]
    [InlineData("card", BillingError.PaymentMethodRequired)]
    public async Task RefusesPlansThatCannotBeSubscribed(string plan, BillingError expected)
    {
        var ex = await Assert.ThrowsAsync<BillingException>(() => Service().SubscribeAsync(_shopper, plan));

        Assert.Equal(expected, ex.Error);
        Assert.Empty(_billing.Subscriptions);
    }

    [Fact]
    public async Task ListsNothingAndCreatesNothingForAShopperWhoNeverSubscribed()
    {
        Assert.Empty(await Service().ListSubscriptionsAsync(_shopper));
        Assert.Empty(_billing.Customers);
    }

    [Fact]
    public void CustomerReferenceIgnoresUserNameCase()
    {
        Assert.Equal(SubscriptionService.CustomerReference("Shopper@Example.com"),
            SubscriptionService.CustomerReference("shopper@example.com"));
    }
}

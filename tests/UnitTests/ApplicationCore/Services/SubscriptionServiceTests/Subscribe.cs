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
    private readonly Subscriber _shopper = new("shopper@example.com", "shopper@example.com", "Sam", "Shopper");

    private SubscriptionService NewService(SubscriberLock? subscriberLock = null) =>
        new(_billing, subscriberLock ?? new SubscriberLock(), Substitute.For<IAppLogger<SubscriptionService>>());

    [Fact]
    public async Task CreatesCustomerAndSubscriptionForNewShopper()
    {
        var result = await NewService().SubscribeAsync(_shopper, "pro");

        Assert.True(result.Created);
        Assert.Equal("pro", result.Subscription.PlanHandle);
        Assert.Single(_billing.Customers);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task ReturnsExistingSubscriptionWhenRepeated()
    {
        var service = NewService();

        var first = await service.SubscribeAsync(_shopper, "pro");
        var second = await service.SubscribeAsync(_shopper, "pro");

        Assert.False(second.Created);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task CreatesOnlyOneWhenClickedRepeatedlyAtOnce()
    {
        var service = NewService();

        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => service.SubscribeAsync(_shopper, "pro")));

        Assert.Single(results, r => r.Created);
        Assert.Single(_billing.Customers);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task CreatesOnlyOneWhenInstancesDoNotShareALock()
    {
        // Two hosts behind a load balancer: only the billing system's unique references protect us.
        var results = await Task.WhenAll(
            NewService(new SubscriberLock()).SubscribeAsync(_shopper, "pro"),
            NewService(new SubscriberLock()).SubscribeAsync(_shopper, "pro"));

        Assert.Equal(results[0].Subscription.Id, results[1].Subscription.Id);
        Assert.Single(results, r => r.Created);
        Assert.Single(_billing.Customers);
        Assert.Single(_billing.Subscriptions);
    }

    [Theory]
    [InlineData("canceled")]
    [InlineData("expired")]
    [InlineData("trial_ended")]
    public async Task AllowsSubscribingAgainAfterASubscriptionEnded(string endedState)
    {
        var service = NewService();
        var first = await service.SubscribeAsync(_shopper, "pro");
        _billing.Subscriptions[0] = (_billing.Subscriptions[0].CustomerId, first.Subscription with { State = endedState });

        var second = await service.SubscribeAsync(_shopper, "pro");

        Assert.True(second.Created);
        Assert.NotEqual(first.Subscription.Reference, second.Subscription.Reference);
    }

    [Theory]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    [InlineData("trialing")]
    public async Task DoesNotDuplicateASubscriptionThatCanStillRecover(string state)
    {
        var service = NewService();
        var first = await service.SubscribeAsync(_shopper, "pro");
        _billing.Subscriptions[0] = (_billing.Subscriptions[0].CustomerId, first.Subscription with { State = state });

        var second = await service.SubscribeAsync(_shopper, "pro");

        Assert.False(second.Created);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task RecoversTheSubscriptionWhenTheReplyIsLost()
    {
        _billing.LoseNextReply = true;

        var result = await NewService().SubscribeAsync(_shopper, "pro");

        Assert.True(result.Created);
        Assert.Single(_billing.Subscriptions);
    }

    [Theory]
    [InlineData("no-such-plan", BillingErrorKind.PlanNotFound)]
    [InlineData("card-only", BillingErrorKind.Rejected)]
    public async Task RefusesWithoutCreatingAnything(string planHandle, BillingErrorKind expected)
    {
        var exception = await Assert.ThrowsAsync<BillingException>(() => NewService().SubscribeAsync(_shopper, planHandle));

        Assert.Equal(expected, exception.Kind);
        Assert.Empty(_billing.Customers);
        Assert.Empty(_billing.Subscriptions);
    }

    [Fact]
    public async Task ListingDoesNotCreateACustomer()
    {
        var subscriptions = await NewService().ListSubscriptionsAsync(_shopper);

        Assert.Empty(subscriptions);
        Assert.Empty(_billing.Customers);
    }

    [Fact]
    public async Task ListsOnlyThisShopsPlansNewestFirst()
    {
        _billing.Customers[_shopper.Reference] = new BillingCustomer(1, _shopper.Reference);
        _billing.Subscriptions.Add((1, FakeBillingGateway.Subscription(10, "basic", "canceled")));
        _billing.Subscriptions.Add((1, FakeBillingGateway.Subscription(11, "pro", "active")));
        _billing.Subscriptions.Add((1, FakeBillingGateway.Subscription(12, "other", "active", isCatalogPlan: false)));

        var subscriptions = await NewService().ListSubscriptionsAsync(_shopper);

        Assert.Equal(new long[] { 11, 10 }, subscriptions.Select(s => s.Id));
    }
}

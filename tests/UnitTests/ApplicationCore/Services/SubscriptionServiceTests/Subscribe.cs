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
    private readonly Subscriber _subscriber = new("Shopper@Example.com", "Shopper@Example.com");

    private SubscriptionService NewService() =>
        new(_billing, new SubscriberLock(), Substitute.For<IAppLogger<SubscriptionService>>());

    [Fact]
    public async Task CreatesCustomerAndSubscriptionForNewSubscriber()
    {
        var result = await NewService().SubscribeAsync(_subscriber, "pro");

        Assert.False(result.AlreadySubscribed);
        Assert.Equal("pro", result.Subscription.PlanHandle);
        Assert.Equal(299m, result.Subscription.Price);
        Assert.NotNull(result.Subscription.NextBillingAt);
        Assert.Equal(1, _billing.CustomerCount);
    }

    [Fact]
    public async Task ReturnsExistingSubscriptionWhenRepeated()
    {
        var service = NewService();

        var first = await service.SubscribeAsync(_subscriber, "pro");
        var second = await service.SubscribeAsync(_subscriber, "PRO");

        Assert.True(second.AlreadySubscribed);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
        Assert.Equal(1, _billing.SubscriptionCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConcurrentRequestsCreateOneCustomerAndOneSubscription(bool sameProcess)
    {
        var shared = NewService();

        // A new service per request has its own lock, which models separate application instances.
        var results = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => (sameProcess ? shared : NewService()).SubscribeAsync(_subscriber, "pro")));

        Assert.Equal(1, _billing.CustomerCount);
        Assert.Equal(1, _billing.SubscriptionCount);
        Assert.Single(results, r => !r.AlreadySubscribed);
        Assert.Single(results.Select(r => r.Subscription.Id).Distinct());
    }

    [Fact]
    public async Task ReadsBackTheWinnerWhenAnotherInstanceCreatedFirst()
    {
        var service = NewService();
        var first = await service.SubscribeAsync(_subscriber, "pro");
        _billing.StaleListResponses = 1;

        var second = await service.SubscribeAsync(_subscriber, "pro");

        Assert.True(second.AlreadySubscribed);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
        Assert.Equal(1, _billing.SubscriptionCount);
    }

    [Fact]
    public async Task DoesNotCreateASecondWhenTheHolderOfTheReferenceCannotBeRead()
    {
        var service = NewService();
        await service.SubscribeAsync(_subscriber, "pro");
        _billing.StaleListResponses = 1;
        _billing.HideFromLookup = true;

        var exception = await Assert.ThrowsAsync<BillingException>(() => service.SubscribeAsync(_subscriber, "pro"));

        Assert.Equal(BillingFailure.Unavailable, exception.Failure);
        Assert.Equal(1, _billing.SubscriptionCount);
    }

    [Theory]
    [InlineData("canceled")]
    [InlineData("expired")]
    [InlineData("trial_ended")]
    public async Task CreatesANewSubscriptionAfterThePreviousOneEnded(string state)
    {
        var service = NewService();
        var first = await service.SubscribeAsync(_subscriber, "pro");
        _billing.SetState(first.Subscription.Id, state);

        var second = await service.SubscribeAsync(_subscriber, "pro");

        Assert.False(second.AlreadySubscribed);
        Assert.NotEqual(first.Subscription.Id, second.Subscription.Id);
    }

    [Theory]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    [InlineData("suspended")]
    public async Task TreatsATroubledSubscriptionAsStillHeld(string state)
    {
        var service = NewService();
        var first = await service.SubscribeAsync(_subscriber, "pro");
        _billing.SetState(first.Subscription.Id, state);

        var second = await service.SubscribeAsync(_subscriber, "pro");

        Assert.True(second.AlreadySubscribed);
        Assert.Equal(1, _billing.SubscriptionCount);
    }

    [Fact]
    public async Task AllowsADifferentPlanAlongsideAnExistingOne()
    {
        var service = NewService();
        await service.SubscribeAsync(_subscriber, "pro");

        var result = await service.SubscribeAsync(_subscriber, "basic");

        Assert.False(result.AlreadySubscribed);
        Assert.Equal(1, _billing.CustomerCount);
        Assert.Equal(2, _billing.SubscriptionCount);
    }

    [Fact]
    public async Task RejectsAnUnknownPlanWithoutCreatingAnything()
    {
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(
            () => NewService().SubscribeAsync(_subscriber, "no-such-plan"));

        Assert.Equal(0, _billing.CustomerCount);
    }

    [Fact]
    public async Task RejectsAPlanThatRequiresAPaymentMethodWithoutCreatingAnything()
    {
        var exception = await Assert.ThrowsAsync<BillingException>(
            () => NewService().SubscribeAsync(_subscriber, "card-only"));

        Assert.Equal(BillingFailure.Rejected, exception.Failure);
        Assert.Equal(0, _billing.CustomerCount);
        Assert.Equal(0, _billing.SubscriptionCount);
    }

    [Fact]
    public async Task ListingDoesNotCreateACustomer()
    {
        var subscriptions = await NewService().ListSubscriptionsAsync(_subscriber);

        Assert.Empty(subscriptions);
        Assert.Equal(0, _billing.CustomerCount);
    }

    [Fact]
    public void BillingReferenceIgnoresUserNameCasing()
    {
        Assert.Equal(_subscriber.BillingReference, new Subscriber("shopper@example.com", "x").BillingReference);
    }
}

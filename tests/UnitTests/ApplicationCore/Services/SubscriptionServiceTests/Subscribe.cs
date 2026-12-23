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
    private readonly SubscriberIdentity _user = new("Demo.User@example.com", "Demo.User@example.com");

    private SubscriptionService CreateService() =>
        new(_billing, new KeyedAsyncLock(), Substitute.For<IAppLogger<SubscriptionService>>());

    [Fact]
    public async Task CreatesCustomerAndSubscriptionForANewUser()
    {
        var result = await CreateService().SubscribeAsync(_user, "pro");

        Assert.True(result.Created);
        Assert.Equal("pro", result.Subscription.PlanHandle);
        var customer = Assert.Single(_billing.CustomerRequests);
        Assert.Equal("eshoponweb:demo.user@example.com", customer.Reference);
        Assert.Equal("Demo.User", customer.FirstName);
        Assert.Equal(_user.Email, customer.Email);
    }

    [Fact]
    public async Task ReturnsTheExistingSubscriptionWhenRepeated()
    {
        var service = CreateService();
        var first = await service.SubscribeAsync(_user, "pro");

        var second = await service.SubscribeAsync(_user, "PRO");

        Assert.False(second.Created);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
        Assert.Single(_billing.Customers);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task CreatesOneCustomerAndOneSubscriptionUnderConcurrency()
    {
        var service = CreateService();

        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => service.SubscribeAsync(_user, "pro")));

        Assert.Single(results, r => r.Created);
        Assert.Single(results.Select(r => r.Subscription.Id).Distinct());
        Assert.Single(_billing.CustomerRequests);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task TwoInstancesRacingEndUpWithOneSubscription()
    {
        // The other instance does not share our lock. It wins with the same derived reference.
        _billing.BeforeCreate = request =>
        {
            _billing.BeforeCreate = null;
            _billing.Add(request.CustomerId, request.PlanHandle, request.Reference);
        };

        var result = await CreateService().SubscribeAsync(_user, "pro");

        Assert.False(result.Created);
        Assert.Equal(Assert.Single(_billing.Subscriptions).Subscription.Id, result.Subscription.Id);
    }

    [Fact]
    public async Task RecoversWhenTheCreateResponseIsLost()
    {
        _billing.LoseCreateResponse = true;

        var result = await CreateService().SubscribeAsync(_user, "pro");

        Assert.Equal(Assert.Single(_billing.Subscriptions).Subscription.Id, result.Subscription.Id);
    }

    [Fact]
    public async Task ReportsTheFailureWhenNothingWasCreated()
    {
        _billing.BeforeCreate = _ => throw new BillingException(BillingFailure.Unavailable, "down");

        var exception = await Assert.ThrowsAsync<BillingException>(() => CreateService().SubscribeAsync(_user, "pro"));

        Assert.Equal(BillingFailure.Unavailable, exception.Failure);
    }

    [Theory]
    [InlineData("canceled")]
    [InlineData("expired")]
    [InlineData("trial_ended")]
    [InlineData("failed_to_create")]
    public async Task AllowsSubscribingAgainAfterTheSubscriptionEnded(string endState)
    {
        var service = CreateService();
        var first = await service.SubscribeAsync(_user, "pro");
        _billing.SetState(first.Subscription.Id, endState);

        var second = await service.SubscribeAsync(_user, "pro");

        Assert.True(second.Created);
        Assert.NotEqual(first.Subscription.Reference, second.Subscription.Reference);
    }

    [Theory]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    [InlineData("suspended")]
    [InlineData("some_future_state")]
    public async Task DoesNotEnrollTwiceWhileTheSubscriptionStillExists(string state)
    {
        var service = CreateService();
        var first = await service.SubscribeAsync(_user, "pro");
        _billing.SetState(first.Subscription.Id, state);

        var second = await service.SubscribeAsync(_user, "pro");

        Assert.False(second.Created);
    }

    [Fact]
    public async Task TreatsEachPlanSeparately()
    {
        var service = CreateService();
        await service.SubscribeAsync(_user, "pro");

        var result = await service.SubscribeAsync(_user, "basic");

        Assert.True(result.Created);
        Assert.Single(_billing.Customers);
        Assert.Equal(2, _billing.Subscriptions.Count);
    }

    [Fact]
    public async Task RejectsAnUnknownPlanWithoutCreatingAnything()
    {
        await Assert.ThrowsAsync<PlanNotFoundException>(() => CreateService().SubscribeAsync(_user, "gold"));

        Assert.Empty(_billing.Customers);
    }

    [Fact]
    public async Task RejectsAPlanThatNeedsAPaymentMethod()
    {
        await Assert.ThrowsAsync<PaymentMethodRequiredException>(
            () => CreateService().SubscribeAsync(_user, "card-only"));

        Assert.Empty(_billing.Subscriptions);
    }

    [Fact]
    public async Task ListsNothingAndCreatesNoCustomerForANonSubscriber()
    {
        var subscriptions = await CreateService().ListSubscriptionsAsync(_user);

        Assert.Empty(subscriptions);
        Assert.Empty(_billing.CustomerRequests);
    }
}

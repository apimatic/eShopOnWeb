using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services;

public class SubscriptionServiceTests
{
    private const string USER_NAME = "shopper@example.com";
    private static readonly BillingPlan _pro = new() { Id = 1, Handle = "pro", Name = "Pro", PriceInCents = 29900 };
    private static readonly BillingPlan _basic = new() { Id = 2, Handle = "basic", Name = "Basic", PriceInCents = 2900 };
    private static readonly BillingPlan _card = new() { Id = 3, Handle = "card", Name = "Card", RequiresPaymentMethod = true };

    private readonly IBillingGateway _gateway = Substitute.For<IBillingGateway>();
    private readonly ISubscriberLookup _subscribers = Substitute.For<ISubscriberLookup>();
    private readonly SubscriptionService _service;
    private BillingCustomer? _customer;

    public SubscriptionServiceTests()
    {
        _subscribers.FindByUserNameAsync(USER_NAME).Returns(new Subscriber("SHOPPER@EXAMPLE.COM", USER_NAME));
        _gateway.ListPlansAsync().ReturnsForAnyArgs(new[] { _pro, _basic, _card });
        _gateway.FindCustomerAsync(default!).ReturnsForAnyArgs(_ => _customer);
        _gateway.CreateCustomerAsync(default!, default!, default!, default!)
            .ReturnsForAnyArgs(call => _customer = new BillingCustomer(7, call.ArgAt<string>(0)));
        _gateway.CreateSubscriptionAsync(default!, default, default!)
            .ReturnsForAnyArgs(call => Subscription(_pro, "active", call.ArgAt<string>(0)));
        GivenSubscriptions();
        _service = new SubscriptionService(_gateway, _subscribers, Substitute.For<IAppLogger<SubscriptionService>>());
    }

    [Fact]
    public async Task CreatesCustomerAndSubscriptionForNewSubscriber()
    {
        var result = await _service.SubscribeAsync(USER_NAME, "pro");

        Assert.False(result.AlreadySubscribed);
        await _gateway.Received(1).CreateCustomerAsync(Arg.Any<string>(), "shopper", Arg.Any<string>(), USER_NAME, Arg.Any<CancellationToken>());
        await _gateway.Received(1).CreateSubscriptionAsync($"{_customer!.Reference}-pro-1", 7, "pro", Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("active")]
    [InlineData("trialing")]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    [InlineData("a_future_state")]
    public async Task ReturnsExistingSubscriptionToSamePlan(string state)
    {
        GivenSubscriptions(Subscription(_pro, state, "any"));

        var result = await _service.SubscribeAsync(USER_NAME, "pro");

        Assert.True(result.AlreadySubscribed);
        await _gateway.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default!, default, default!);
    }

    [Fact]
    public async Task CreatesSubscriptionWhenOnlyAnotherPlanIsHeld()
    {
        GivenSubscriptions(Subscription(_basic, "active", "any"));

        var result = await _service.SubscribeAsync(USER_NAME, "pro");

        Assert.False(result.AlreadySubscribed);
    }

    [Theory]
    [InlineData("canceled")]
    [InlineData("expired")]
    public async Task ResubscribesUnderNewReferenceWhenEarlierSubscriptionEnded(string state)
    {
        await _service.SubscribeAsync(USER_NAME, "pro");
        GivenSubscriptions(Subscription(_pro, state, $"{_customer!.Reference}-pro-1"));

        var result = await _service.SubscribeAsync(USER_NAME, "pro");

        Assert.False(result.AlreadySubscribed);
        await _gateway.Received(1).CreateSubscriptionAsync($"{_customer.Reference}-pro-2", 7, "pro", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UsesCustomerCreatedConcurrentlyElsewhere()
    {
        _gateway.CreateCustomerAsync(default!, default!, default!, default!).ThrowsAsyncForAnyArgs(call =>
        {
            _customer = new BillingCustomer(8, call.ArgAt<string>(0));
            return new BillingRejectedException("Reference: must be unique - that value has been taken.");
        });
        _customer = null; // Replacing the default setup above has invoked it

        await _service.SubscribeAsync(USER_NAME, "pro");

        await _gateway.Received(1).CreateSubscriptionAsync(Arg.Any<string>(), 8, "pro", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReturnsSubscriptionCreatedConcurrentlyElsewhere()
    {
        GivenCreateSubscriptionFails(new BillingRejectedException("Reference: must be unique - that value has been taken."));
        _gateway.FindSubscriptionAsync(default!).ReturnsForAnyArgs(Subscription(_pro, "active", "any"));

        var result = await _service.SubscribeAsync(USER_NAME, "pro");

        Assert.True(result.AlreadySubscribed);
    }

    [Fact]
    public async Task RecoversSubscriptionWhenResponseWasLost()
    {
        GivenCreateSubscriptionFails(new BillingUnavailableException("timeout"));
        _gateway.FindSubscriptionAsync(default!).ReturnsForAnyArgs(Subscription(_pro, "active", "any"));

        var result = await _service.SubscribeAsync(USER_NAME, "pro");

        Assert.False(result.AlreadySubscribed);
    }

    [Fact]
    public async Task SurfacesOriginalErrorWhenNothingWasCreated()
    {
        GivenCreateSubscriptionFails(new BillingRejectedException("No."));
        _gateway.FindSubscriptionAsync(default!).ThrowsAsyncForAnyArgs(new BillingUnavailableException("down"));

        var exception = await Assert.ThrowsAsync<BillingRejectedException>(() => _service.SubscribeAsync(USER_NAME, "pro"));

        Assert.Equal("No.", exception.Message);
    }

    [Fact]
    public async Task RefusesUnknownPlanAndPlanNeedingPaymentMethodWithoutCreatingCustomer()
    {
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() => _service.SubscribeAsync(USER_NAME, "nope"));
        await Assert.ThrowsAsync<BillingRejectedException>(() => _service.SubscribeAsync(USER_NAME, "card"));

        await _gateway.DidNotReceiveWithAnyArgs().CreateCustomerAsync(default!, default!, default!, default!);
    }

    [Fact]
    public async Task ThrowsWhenUserNoLongerExists()
    {
        await Assert.ThrowsAsync<SubscriberNotFoundException>(() => _service.ListSubscriptionsAsync("gone@example.com"));
    }

    [Fact]
    public async Task ListsNothingForUserWithoutCustomer()
    {
        Assert.Empty(await _service.ListSubscriptionsAsync(USER_NAME));
        await _gateway.DidNotReceiveWithAnyArgs().ListSubscriptionsAsync(default);
    }

    [Theory]
    [InlineData("active", false, true)]
    [InlineData("active", true, false)]
    [InlineData("canceled", false, false)]
    [InlineData("on_hold", false, false)]
    public void NextBillingDateIsOnlySetWhenBillingContinues(string state, bool cancelAtEndOfPeriod, bool expected)
    {
        var subscription = Subscription(_pro, state, "any") with
        {
            NextAssessmentAt = DateTimeOffset.UtcNow,
            CancelAtEndOfPeriod = cancelAtEndOfPeriod
        };

        Assert.Equal(expected, subscription.NextBillingDate.HasValue);
    }

    private void GivenSubscriptions(params BillingSubscription[] subscriptions)
        => _gateway.ListSubscriptionsAsync(default).ReturnsForAnyArgs(subscriptions);

    private void GivenCreateSubscriptionFails(Exception exception)
        => _gateway.CreateSubscriptionAsync(default!, default, default!).ThrowsAsyncForAnyArgs(exception);

    private static BillingSubscription Subscription(BillingPlan plan, string state, string reference)
        => new() { Id = 100, PlanId = plan.Id, PlanHandle = plan.Handle, State = state, Reference = reference };
}

using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class Subscribe
{
    private const string USER = "Jane@Example.com";
    private const string CUSTOMER_REFERENCE = "eshoponweb:user:jane@example.com";
    private const long CUSTOMER_ID = 42;

    private readonly IBillingGateway _gateway = Substitute.For<IBillingGateway>();
    private readonly ISubscriberDirectory _directory = Substitute.For<ISubscriberDirectory>();
    private readonly SubscriptionService _service;

    public Subscribe()
    {
        _directory.FindAsync(Arg.Any<string>()).Returns(new Subscriber(USER, USER));
        _gateway.ListPlansAsync().Returns(new[]
        {
            new SubscriptionPlan { Handle = "pro", Name = "Pro" },
            new SubscriptionPlan { Handle = "card-only", Name = "Card only", RequiresPaymentMethod = true }
        });
        _gateway.CreateSubscriptionAsync(default, default!, default!)
            .ReturnsForAnyArgs(call => Running(call.ArgAt<string>(1), call.ArgAt<string>(2)));
        _service = new SubscriptionService(_gateway, _directory, Substitute.For<IAppLogger<SubscriptionService>>());
    }

    private static PlanSubscription Running(string plan, string reference) => new() { Id = 1, State = "active", PlanHandle = plan, Reference = reference };

    private static PlanSubscription Ended(string plan, string reference) => Running(plan, reference) with { State = "canceled" };

    private void GivenCustomerWith(params PlanSubscription[] subscriptions)
    {
        _gateway.FindCustomerIdAsync(CUSTOMER_REFERENCE).Returns(CUSTOMER_ID);
        _gateway.ListSubscriptionsAsync(CUSTOMER_ID).Returns(subscriptions);
    }

    [Fact]
    public async Task CreatesCustomerAndSubscriptionForNewSubscriber()
    {
        _gateway.CreateCustomerAsync(CUSTOMER_REFERENCE, Arg.Any<Subscriber>()).Returns(CUSTOMER_ID);

        var result = await _service.SubscribeAsync(USER, "pro");

        Assert.True(result.Created);
        await _gateway.Received(1).CreateSubscriptionAsync(CUSTOMER_ID, "pro", $"{CUSTOMER_REFERENCE}:pro:1");
    }

    [Theory]
    [InlineData("active")]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    [InlineData("some_future_state")]
    public async Task ReturnsExistingSubscriptionThatHasNotEnded(string state)
    {
        GivenCustomerWith(Running("pro", "r") with { State = state });

        var result = await _service.SubscribeAsync(USER, "PRO");

        Assert.False(result.Created);
        Assert.Equal(state, result.Subscription.State);
        await _gateway.DidNotReceiveWithAnyArgs().CreateCustomerAsync(default!, default!);
        await _gateway.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default, default!, default!);
    }

    [Fact]
    public async Task UsesFreshReferenceWhenResubscribingAfterCancellation()
    {
        GivenCustomerWith(Ended("pro", $"{CUSTOMER_REFERENCE}:pro:1"), Running("basic", $"{CUSTOMER_REFERENCE}:basic:1"));

        var result = await _service.SubscribeAsync(USER, "pro");

        Assert.True(result.Created);
        await _gateway.Received(1).CreateSubscriptionAsync(CUSTOMER_ID, "pro", $"{CUSTOMER_REFERENCE}:pro:2");
    }

    [Fact]
    public async Task UsesFreshReferenceWhenSubscriptionWasMovedToAnotherPlan()
    {
        GivenCustomerWith(Running("basic", $"{CUSTOMER_REFERENCE}:pro:1"));

        await _service.SubscribeAsync(USER, "pro");

        await _gateway.Received(1).CreateSubscriptionAsync(CUSTOMER_ID, "pro", $"{CUSTOMER_REFERENCE}:pro:2");
    }

    [Fact]
    public async Task UsesCustomerCreatedConcurrentlyByAnotherServer()
    {
        _gateway.FindCustomerIdAsync(CUSTOMER_REFERENCE).Returns(null, CUSTOMER_ID);
        _gateway.CreateCustomerAsync(default!, default!).ThrowsAsyncForAnyArgs(new BillingRequestRejectedException(new[] { "taken" }));

        await _service.SubscribeAsync(USER, "pro");

        await _gateway.Received(1).CreateSubscriptionAsync(CUSTOMER_ID, "pro", Arg.Any<string>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReturnsSubscriptionThatExistsDespiteFailedCreate(bool answerLost)
    {
        GivenCustomerWith();
        var reference = $"{CUSTOMER_REFERENCE}:pro:1";
        _gateway.FindSubscriptionAsync(reference).Returns(Running("pro", reference));
        _gateway.CreateSubscriptionAsync(default, default!, default!).ThrowsAsyncForAnyArgs(answerLost
            ? new BillingUnavailableException("timeout")
            : new BillingRequestRejectedException(new[] { "taken" }));

        var result = await _service.SubscribeAsync(USER, "pro");

        Assert.Equal(reference, result.Subscription.Reference);
        Assert.Equal(answerLost, result.Created);
    }

    [Fact]
    public async Task PropagatesFailureWhenNothingWasCreated()
    {
        GivenCustomerWith();
        _gateway.FindSubscriptionAsync(Arg.Any<string>()).Returns((PlanSubscription?)null);
        _gateway.CreateSubscriptionAsync(default, default!, default!).ThrowsAsyncForAnyArgs(new BillingUnavailableException("timeout"));

        await Assert.ThrowsAsync<BillingUnavailableException>(() => _service.SubscribeAsync(USER, "pro"));
    }

    [Fact]
    public async Task RejectsUnknownPlanWithoutTouchingCustomers()
    {
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() => _service.SubscribeAsync(USER, "nope"));

        await _gateway.DidNotReceiveWithAnyArgs().CreateCustomerAsync(default!, default!);
    }

    [Fact]
    public async Task RejectsPlanRequiringPaymentMethodWithoutTouchingCustomers()
    {
        await Assert.ThrowsAsync<PaymentMethodRequiredException>(() => _service.SubscribeAsync(USER, "card-only"));

        await _gateway.DidNotReceiveWithAnyArgs().CreateCustomerAsync(default!, default!);
    }

    [Fact]
    public async Task RejectsUserThatNoLongerExists()
    {
        _directory.FindAsync(Arg.Any<string>()).Returns((Subscriber?)null);

        await Assert.ThrowsAsync<SubscriberNotFoundException>(() => _service.SubscribeAsync(USER, "pro"));
        await Assert.ThrowsAsync<SubscriberNotFoundException>(() => _service.ListSubscriptionsAsync(USER));
    }
}

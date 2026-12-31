using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.UnitTests.Builders;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class Subscribe
{
    private const string UserName = "Shopper@Example.com";
    private const string CustomerReference = "shopper@example.com";
    private const string FirstReference = "shopper@example.com/gold/1";
    private const long CustomerId = 42;

    private static readonly SubscriptionPlan _plan = new("gold", "Gold", null, 10m, "USD", 1, "month", false);

    private readonly IBillingGateway _gateway = Substitute.For<IBillingGateway>();
    private readonly IUserEmailLookup _emails = Substitute.For<IUserEmailLookup>();
    private readonly SubscriptionService _service;

    public Subscribe()
    {
        _gateway.ListPlansAsync(default).ReturnsForAnyArgs(new[] { _plan });
        _gateway.FindCustomerIdAsync(CustomerReference, Arg.Any<CancellationToken>()).Returns(CustomerId);
        GivenSubscriptions();
        _gateway.CreateSubscriptionAsync(default, default!, default!, default)
            .ReturnsForAnyArgs(call => NewSubscription(call.ArgAt<string>(2)));

        _service = new SubscriptionService(_gateway, _emails, Substitute.For<IAppLogger<SubscriptionService>>(), new ImmediateTimeProvider());
    }

    private void GivenSubscriptions(params CustomerSubscription[] subscriptions)
        => _gateway.ListSubscriptionsAsync(CustomerId, Arg.Any<CancellationToken>()).Returns(subscriptions);

    private static CustomerSubscription NewSubscription(string reference, string state = "active", string plan = "gold")
        => new() { Id = 7, Reference = reference, State = state, PlanHandle = plan };

    [Fact]
    public async Task CreatesSubscriptionForExistingCustomer()
    {
        var result = await _service.SubscribeAsync(UserName, "gold");

        Assert.True(result.Created);
        await _gateway.Received(1).CreateSubscriptionAsync(CustomerId, _plan, FirstReference, Arg.Any<CancellationToken>());
        await _gateway.DidNotReceiveWithAnyArgs().CreateCustomerAsync(default!, default);
    }

    [Fact]
    public async Task CreatesCustomerWithAccountEmailWhenMissing()
    {
        _gateway.FindCustomerIdAsync(CustomerReference, Arg.Any<CancellationToken>()).Returns((long?)null);
        _gateway.CreateCustomerAsync(default!, default).ReturnsForAnyArgs(CustomerId);
        _emails.GetEmailAsync(UserName).Returns("changed@example.com");

        var result = await _service.SubscribeAsync(UserName, "gold");

        Assert.True(result.Created);
        await _gateway.Received(1).CreateCustomerAsync(
            new BillingCustomer(CustomerReference, "changed", "Customer", "changed@example.com"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UsesCustomerCreatedConcurrentlyElsewhere()
    {
        _gateway.FindCustomerIdAsync(CustomerReference, Arg.Any<CancellationToken>()).Returns(null, null, CustomerId);
        _gateway.CreateCustomerAsync(default!, default).ThrowsAsyncForAnyArgs(new BillingDuplicateException(CustomerReference));

        var result = await _service.SubscribeAsync(UserName, "gold");

        Assert.True(result.Created);
        await _gateway.Received(1).CreateSubscriptionAsync(CustomerId, _plan, FirstReference, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("active")]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    [InlineData("a_state_added_later")]
    public async Task ReturnsCurrentSubscriptionInsteadOfCreatingAnother(string state)
    {
        var current = NewSubscription(FirstReference, state);
        GivenSubscriptions(current);

        var result = await _service.SubscribeAsync(UserName, "gold");

        Assert.Equal(new SubscribeResult(current, Created: false), result);
        await _gateway.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default, default!, default!, default);
    }

    [Fact]
    public async Task CreatesSubscriptionWhenCurrentOneIsForAnotherPlan()
    {
        GivenSubscriptions(NewSubscription("shopper@example.com/silver/1", plan: "silver"));

        Assert.True((await _service.SubscribeAsync(UserName, "gold")).Created);
    }

    [Fact]
    public async Task TakesNextFreeReferenceAfterEndedSubscriptions()
    {
        GivenSubscriptions(NewSubscription(FirstReference, "canceled"), NewSubscription("shopper@example.com/gold/3", "expired"));

        var result = await _service.SubscribeAsync(UserName, "gold");

        Assert.True(result.Created);
        Assert.Equal("shopper@example.com/gold/2", result.Subscription.Reference);
    }

    [Fact]
    public async Task WaitsForSubscriptionBeingCreatedConcurrentlyElsewhere()
    {
        _gateway.CreateSubscriptionAsync(default, default!, default!, default)
            .ThrowsAsyncForAnyArgs(new BillingDuplicateException(FirstReference));
        _gateway.FindSubscriptionAsync(FirstReference, Arg.Any<CancellationToken>())
            .Returns(null, NewSubscription(FirstReference, "pending"), NewSubscription(FirstReference));

        var result = await _service.SubscribeAsync(UserName, "gold");

        Assert.False(result.Created);
        Assert.Equal("active", result.Subscription.State);
    }

    [Fact]
    public async Task ReportsUnavailableWhenDuplicateCannotBeFound()
    {
        _gateway.CreateSubscriptionAsync(default, default!, default!, default)
            .ThrowsAsyncForAnyArgs(new BillingDuplicateException(FirstReference));

        await Assert.ThrowsAsync<BillingUnavailableException>(() => _service.SubscribeAsync(UserName, "gold"));
    }

    [Fact]
    public async Task RejectsUnknownPlanWithoutCreatingAnything()
    {
        _gateway.FindCustomerIdAsync(CustomerReference, Arg.Any<CancellationToken>()).Returns((long?)null);

        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() => _service.SubscribeAsync(UserName, "bronze"));

        await _gateway.DidNotReceiveWithAnyArgs().CreateCustomerAsync(default!, default);
    }

    [Theory]
    [InlineData("active", false, true)]
    [InlineData("active", true, false)]
    [InlineData("on_hold", false, false)]
    [InlineData("canceled", false, false)]
    public void NextBillingDateIsOnlySetWhenBillingWillHappen(string state, bool cancelAtEndOfPeriod, bool expected)
    {
        var subscription = NewSubscription(FirstReference, state) with
        {
            NextAssessmentAt = DateTimeOffset.UnixEpoch,
            CancelAtEndOfPeriod = cancelAtEndOfPeriod
        };

        Assert.Equal(expected, subscription.NextBillingDate.HasValue);
    }
}

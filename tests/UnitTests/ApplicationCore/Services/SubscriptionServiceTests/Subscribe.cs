using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class Subscribe
{
    private const long CustomerId = 7;
    private const string FirstReference = "eshoponweb:shopper@example.com:pro:1";
    private const string SecondReference = "eshoponweb:shopper@example.com:pro:2";

    private readonly ISubscriptionBillingGateway _billing = Substitute.For<ISubscriptionBillingGateway>();
    private readonly Subscriber _subscriber = new("Shopper@Example.com", "Shopper@Example.com");
    private readonly SubscriptionService _service;

    public Subscribe()
    {
        _service = new SubscriptionService(_billing, Substitute.For<IAppLogger<SubscriptionService>>());
        _billing.ListPlansAsync().ReturnsForAnyArgs(new[]
        {
            new SubscriptionPlan { Handle = "pro", Name = "Pro" },
            new SubscriptionPlan { Handle = "basic", Name = "Basic" },
            new SubscriptionPlan { Handle = "card-only", Name = "Card only", RequiresPaymentMethod = true }
        });
        _billing.FindCustomerIdAsync("eshoponweb:shopper@example.com", Arg.Any<CancellationToken>()).Returns(CustomerId);
        GivenSubscriptions();
        _billing.CreateSubscriptionAsync(default, default!, default!).ReturnsForAnyArgs(c => Subscription(c.ArgAt<string>(2), "active", c.ArgAt<string>(1)));
    }

    private void GivenSubscriptions(params CustomerSubscription[] subscriptions) =>
        _billing.ListSubscriptionsAsync(CustomerId, Arg.Any<CancellationToken>()).Returns(subscriptions);

    private static CustomerSubscription Subscription(string reference, string state, string plan = "pro") =>
        new() { Id = 1, Reference = reference, State = state, PlanHandle = plan };

    private Task AssertNothingCreated() =>
        _billing.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default, default!, default!);

    [Fact]
    public async Task CreatesSubscriptionForExistingCustomer()
    {
        var result = await _service.SubscribeAsync(_subscriber, "PRO");

        Assert.True(result.Created);
        Assert.Equal(FirstReference, result.Subscription.Reference);
        await _billing.Received(1).CreateSubscriptionAsync(CustomerId, "pro", FirstReference, Arg.Any<CancellationToken>());
        await _billing.DidNotReceiveWithAnyArgs().CreateCustomerAsync(default!);
    }

    [Fact]
    public async Task CreatesCustomerWhenThereIsNone()
    {
        _billing.FindCustomerIdAsync(default!).ReturnsForAnyArgs((long?)null);
        _billing.CreateCustomerAsync(_subscriber, Arg.Any<CancellationToken>()).Returns(CustomerId);

        Assert.True((await _service.SubscribeAsync(_subscriber, "pro")).Created);
    }

    [Fact]
    public async Task UsesCustomerCreatedByConcurrentRequest()
    {
        _billing.FindCustomerIdAsync(default!).ReturnsForAnyArgs(null, CustomerId);
        _billing.CreateCustomerAsync(default!).ThrowsAsyncForAnyArgs(new BillingRejectedException("taken"));

        Assert.True((await _service.SubscribeAsync(_subscriber, "pro")).Created);
    }

    [Theory]
    [InlineData("active")]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    [InlineData("unpaid")]
    public async Task ReturnsRunningSubscriptionInsteadOfCreatingAnother(string state)
    {
        GivenSubscriptions(Subscription(FirstReference, state));

        var result = await _service.SubscribeAsync(_subscriber, "pro");

        Assert.False(result.Created);
        await AssertNothingCreated();
    }

    [Fact]
    public async Task ReturnsSubscriptionCreatedByConcurrentRequest()
    {
        _billing.CreateSubscriptionAsync(default, default!, default!).ThrowsAsyncForAnyArgs(new BillingRejectedException("taken"));
        _billing.FindSubscriptionAsync(FirstReference, Arg.Any<CancellationToken>())
            .Returns(Subscription(FirstReference, "pending"), Subscription(FirstReference, "active"));

        var result = await _service.SubscribeAsync(_subscriber, "pro");

        Assert.False(result.Created);
        Assert.Equal("active", result.Subscription.State); // waited for the signup to complete
    }

    [Fact]
    public async Task PropagatesRejectionThatIsNotADuplicate()
    {
        _billing.CreateSubscriptionAsync(default, default!, default!).ThrowsAsyncForAnyArgs(new BillingRejectedException("no"));
        _billing.FindSubscriptionAsync(default!).ReturnsForAnyArgs((CustomerSubscription?)null);

        await Assert.ThrowsAsync<BillingRejectedException>(() => _service.SubscribeAsync(_subscriber, "pro"));
        await _billing.ReceivedWithAnyArgs(1).CreateSubscriptionAsync(default, default!, default!);
    }

    [Fact]
    public async Task CanResubscribeAfterCancellation()
    {
        GivenSubscriptions(Subscription(FirstReference, "canceled"));

        var result = await _service.SubscribeAsync(_subscriber, "pro");

        Assert.True(result.Created);
        Assert.Equal(SecondReference, result.Subscription.Reference);
    }

    [Fact]
    public async Task SubscriptionToAnotherPlanDoesNotCount()
    {
        GivenSubscriptions(Subscription("eshoponweb:shopper@example.com:basic:1", "active", "basic"));

        Assert.True((await _service.SubscribeAsync(_subscriber, "pro")).Created);
    }

    [Fact]
    public async Task RejectsPlanNotOnOfferWithoutTouchingBilling()
    {
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() => _service.SubscribeAsync(_subscriber, "other"));
        await _billing.DidNotReceiveWithAnyArgs().CreateCustomerAsync(default!);
        await AssertNothingCreated();
    }

    [Fact]
    public async Task RejectsPlanRequiringPaymentMethod()
    {
        await Assert.ThrowsAsync<BillingRejectedException>(() => _service.SubscribeAsync(_subscriber, "card-only"));
        await AssertNothingCreated();
    }

    [Theory]
    [InlineData("active", false, true)]
    [InlineData("active", true, false)]
    [InlineData("canceled", false, false)]
    public void NextBillingDateIsOnlySetWhenARenewalWillHappen(string state, bool cancelAtEndOfPeriod, bool expected)
    {
        var subscription = new CustomerSubscription { State = state, NextAssessmentAt = DateTimeOffset.UtcNow, CancelAtEndOfPeriod = cancelAtEndOfPeriod };

        Assert.Equal(expected, subscription.NextBillingDate.HasValue);
    }
}

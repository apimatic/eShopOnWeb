using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class Subscribe
{
    private static readonly Subscriber Shopper = new("shopper@example.com", "shopper@example.com");
    private readonly IBillingGateway _billing = Substitute.For<IBillingGateway>();
    private readonly SubscriptionService _service;

    public Subscribe()
    {
        _billing.ListPlansAsync(default).ReturnsForAnyArgs(new[] { Plan("pro"), Plan("card-only", requiresPayment: true) });
        _billing.FindCustomerByReferenceAsync(default!, default).ReturnsForAnyArgs(new BillingCustomer(7, Shopper.Reference));
        Holds();
        _service = new SubscriptionService(_billing, new SubscriberLock(), Substitute.For<IAppLogger<SubscriptionService>>());
    }

    [Fact]
    public async Task CreatesCustomerAndSubscriptionForANewShopper()
    {
        _billing.FindCustomerByReferenceAsync(default!, default).ReturnsForAnyArgs((BillingCustomer?)null);
        _billing.CreateCustomerAsync(Shopper, default).ReturnsForAnyArgs(new BillingCustomer(9, Shopper.Reference));
        Creates(Subscription("shopper@example.com:pro:1"));

        var result = await _service.SubscribeAsync(Shopper, "pro");

        Assert.True(result.Created);
        await _billing.Received(1).CreateCustomerAsync(Shopper, Arg.Any<CancellationToken>());
        await _billing.Received(1).CreateSubscriptionAsync(9, "pro", "shopper@example.com:pro:1", Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("active")]
    [InlineData("pending")]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    public async Task ReturnsTheExistingLiveSubscription(string state)
    {
        Holds(Subscription("shopper@example.com:pro:1", state));

        var result = await _service.SubscribeAsync(Shopper, "pro");

        Assert.False(result.Created);
        await _billing.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default, default!, default!, default);
    }

    [Theory]
    [InlineData("canceled")]
    [InlineData("expired")]
    [InlineData("failed_to_create")]
    public async Task EnrolsAgainUnderANewReferenceAfterTheSubscriptionEnded(string state)
    {
        Holds(Subscription("shopper@example.com:pro:1", state));
        Creates(Subscription("shopper@example.com:pro:2"));

        var result = await _service.SubscribeAsync(Shopper, "pro");

        Assert.True(result.Created);
        await _billing.Received(1).CreateSubscriptionAsync(7, "pro", "shopper@example.com:pro:2", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReturnsTheWinnerWhenAnotherInstanceCreatedFirst()
    {
        _billing.ListSubscriptionsAsync(default, default).ReturnsForAnyArgs(
            Array.Empty<CustomerSubscription>(),
            new[] { Subscription("shopper@example.com:pro:1") });
        _billing.CreateSubscriptionAsync(default, default!, default!, default)
            .ThrowsAsyncForAnyArgs(new DuplicateBillingReferenceException());

        var result = await _service.SubscribeAsync(Shopper, "pro");

        Assert.False(result.Created);
        await _billing.ReceivedWithAnyArgs(1).CreateSubscriptionAsync(default, default!, default!, default);
    }

    [Fact]
    public async Task DoesNotTryAnotherReferenceWhileTheHolderIsUnaccountedFor()
    {
        _billing.CreateSubscriptionAsync(default, default!, default!, default)
            .ThrowsAsyncForAnyArgs(new DuplicateBillingReferenceException());

        await Assert.ThrowsAsync<SubscriptionInProgressException>(() => _service.SubscribeAsync(Shopper, "pro"));

        await _billing.ReceivedWithAnyArgs(1).CreateSubscriptionAsync(default, default!, default!, default);
    }

    [Fact]
    public async Task RecoversASubscriptionWhoseCreateTimedOut()
    {
        _billing.CreateSubscriptionAsync(default, default!, default!, default)
            .ThrowsAsyncForAnyArgs(new BillingUnavailableException());
        _billing.FindSubscriptionByReferenceAsync("shopper@example.com:pro:1", Arg.Any<CancellationToken>())
            .Returns(Subscription("shopper@example.com:pro:1"));

        var result = await _service.SubscribeAsync(Shopper, "pro");

        Assert.True(result.Created);
    }

    [Fact]
    public async Task ReportsUnavailableWhenNothingWasCreated()
    {
        _billing.CreateSubscriptionAsync(default, default!, default!, default)
            .ThrowsAsyncForAnyArgs(new BillingUnavailableException());

        await Assert.ThrowsAsync<BillingUnavailableException>(() => _service.SubscribeAsync(Shopper, "pro"));
    }

    [Fact]
    public async Task RejectsAnUnknownPlanWithoutCreatingAnything()
    {
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() => _service.SubscribeAsync(Shopper, "nope"));

        await _billing.DidNotReceiveWithAnyArgs().CreateCustomerAsync(default!, default);
    }

    [Fact]
    public async Task RejectsAPlanThatNeedsAPaymentMethod()
    {
        await Assert.ThrowsAsync<BillingRejectedException>(() => _service.SubscribeAsync(Shopper, "card-only"));

        await _billing.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default, default!, default!, default);
    }

    [Fact]
    public async Task ListingNeverCreatesACustomer()
    {
        _billing.FindCustomerByReferenceAsync(default!, default).ReturnsForAnyArgs((BillingCustomer?)null);

        Assert.Empty(await _service.ListSubscriptionsAsync(Shopper));

        await _billing.DidNotReceiveWithAnyArgs().CreateCustomerAsync(default!, default);
    }

    private void Holds(params CustomerSubscription[] subscriptions) =>
        _billing.ListSubscriptionsAsync(default, default).ReturnsForAnyArgs(subscriptions);

    private void Creates(CustomerSubscription subscription) =>
        _billing.CreateSubscriptionAsync(default, default!, default!, default).ReturnsForAnyArgs(subscription);

    private static SubscriptionPlan Plan(string handle, bool requiresPayment = false) =>
        new(handle, handle, null, 1000, 1, "month", requiresPayment);

    private static CustomerSubscription Subscription(string reference, string state = "active") =>
        new(1, reference, state, "pro", "Pro", 1000, "USD", 1, "month", null, null, "remittance");
}

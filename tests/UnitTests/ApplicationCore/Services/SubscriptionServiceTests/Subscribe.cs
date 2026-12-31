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
    private const string USER = "shopper@example.com";
    private const string CUSTOMER_REFERENCE = "eshopweb:shopper@example.com";
    private const string PRO_REFERENCE = CUSTOMER_REFERENCE + "/pro";
    private const long CUSTOMER_ID = 7;

    private static readonly SubscriptionPlan _pro = new("pro", "Pro", null, 299m, "USD", 1, "month", false);
    private static readonly SubscriptionPlan _cardOnly = _pro with { Handle = "card-only", RequiresPaymentMethod = true };
    private static readonly BillingRejectedException _referenceTaken = new(new[] { "Reference: must be unique - that value has been taken." });

    private readonly IBillingGateway _billing = Substitute.For<IBillingGateway>();
    private readonly ISubscriberDirectory _subscribers = Substitute.For<ISubscriberDirectory>();
    private readonly SubscriptionService _service;

    public Subscribe()
    {
        _subscribers.FindAsync(USER).Returns(new Subscriber("Shopper@Example.com", USER));
        _billing.ListPlansAsync(default).ReturnsForAnyArgs(new[] { _pro, _cardOnly });
        _billing.FindCustomerIdAsync(CUSTOMER_REFERENCE, default).Returns(CUSTOMER_ID);
        GivenSubscriptions();
        _service = new SubscriptionService(_billing, _subscribers, Substitute.For<IAppLogger<SubscriptionService>>())
        {
            ReconciliationDelays = new TimeSpan[3]
        };
    }

    private void GivenSubscriptions(params CustomerSubscription[] subscriptions)
        => _billing.ListSubscriptionsAsync(CUSTOMER_ID, default).ReturnsForAnyArgs(subscriptions);

    private static CustomerSubscription Subscription(long id, string state = "active", string plan = "pro", string reference = PRO_REFERENCE)
        => new(id, reference, plan, plan, 299m, "USD", 1, "month", state, DateTimeOffset.UtcNow.AddMonths(1), false, DateTimeOffset.UtcNow);

    private Task ReceivedCreate(string reference)
        => _billing.Received(1).CreateSubscriptionAsync(CUSTOMER_ID, _pro, reference, Arg.Any<CancellationToken>());

    private Task DidNotCreate()
        => _billing.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default, default!, default!, default);

    [Fact]
    public async Task CreatesCustomerAndSubscriptionForNewShopper()
    {
        _billing.FindCustomerIdAsync(CUSTOMER_REFERENCE, default).Returns((long?)null);
        _billing.CreateCustomerAsync(default!, default).ReturnsForAnyArgs(CUSTOMER_ID);
        _billing.CreateSubscriptionAsync(default, default!, default!, default).ReturnsForAnyArgs(Subscription(1));

        var result = await _service.SubscribeAsync(USER, "pro");

        Assert.True(result.Created);
        Assert.Equal(1, result.Subscription.Id);
        await _billing.Received(1).CreateCustomerAsync(
            Arg.Is<BillingCustomer>(c => c.Reference == CUSTOMER_REFERENCE && c.Email == USER), Arg.Any<CancellationToken>());
        await ReceivedCreate(PRO_REFERENCE);
    }

    [Theory]
    [InlineData("active")]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    [InlineData("a_state_added_later")]
    public async Task ReturnsExistingSubscriptionUnlessItEnded(string state)
    {
        GivenSubscriptions(Subscription(1, state));

        var result = await _service.SubscribeAsync(USER, "pro");

        Assert.False(result.Created);
        Assert.Equal(1, result.Subscription.Id);
        await DidNotCreate();
    }

    [Fact]
    public async Task UsesFreshReferenceWhenEarlierSubscriptionEnded()
    {
        GivenSubscriptions(Subscription(1, "canceled"), Subscription(5, "expired", reference: PRO_REFERENCE + "#1"));
        _billing.CreateSubscriptionAsync(default, default!, default!, default).ReturnsForAnyArgs(Subscription(9));

        Assert.True((await _service.SubscribeAsync(USER, "pro")).Created);

        await ReceivedCreate(PRO_REFERENCE + "#5");
    }

    [Fact]
    public async Task UsesFreshReferenceWhenEarlierSubscriptionMovedToAnotherPlan()
    {
        GivenSubscriptions(Subscription(3, plan: "basic"));
        _billing.CreateSubscriptionAsync(default, default!, default!, default).ReturnsForAnyArgs(Subscription(9));

        Assert.True((await _service.SubscribeAsync(USER, "pro")).Created);

        await ReceivedCreate(PRO_REFERENCE + "#3");
    }

    [Fact]
    public async Task WaitsForConcurrentRequestThatTookTheReference()
    {
        _billing.CreateSubscriptionAsync(default, default!, default!, default).ThrowsAsyncForAnyArgs(_referenceTaken);
        _billing.FindSubscriptionAsync(PRO_REFERENCE, default).ReturnsForAnyArgs(null, Subscription(1, "pending"), Subscription(1));

        var result = await _service.SubscribeAsync(USER, "pro");

        Assert.False(result.Created);
        Assert.Equal("active", result.Subscription.State);
    }

    [Fact]
    public async Task WaitsForSubscriptionStillBeingCreated()
    {
        GivenSubscriptions(Subscription(1, "pending"));
        _billing.FindSubscriptionAsync(PRO_REFERENCE, default).ReturnsForAnyArgs(Subscription(1));

        var result = await _service.SubscribeAsync(USER, "pro");

        Assert.Equal("active", result.Subscription.State);
        await DidNotCreate();
    }

    [Fact]
    public async Task RecoversSubscriptionWhenResponseWasLost()
    {
        _billing.CreateSubscriptionAsync(default, default!, default!, default)
            .ThrowsAsyncForAnyArgs(new BillingUnavailableException("timeout", isTransient: true));
        _billing.FindSubscriptionAsync(PRO_REFERENCE, default).ReturnsForAnyArgs(Subscription(1));

        Assert.Equal(1, (await _service.SubscribeAsync(USER, "pro")).Subscription.Id);
    }

    [Fact]
    public async Task ReportsUnavailableWhenOutcomeStaysUnknown()
    {
        _billing.CreateSubscriptionAsync(default, default!, default!, default).ThrowsAsyncForAnyArgs(_referenceTaken);
        _billing.FindSubscriptionAsync(default!, default).ReturnsForAnyArgs((CustomerSubscription?)null);

        var exception = await Assert.ThrowsAsync<BillingUnavailableException>(() => _service.SubscribeAsync(USER, "pro"));

        Assert.True(exception.IsTransient);
    }

    [Fact]
    public async Task UsesCustomerCreatedByConcurrentRequest()
    {
        _billing.FindCustomerIdAsync(CUSTOMER_REFERENCE, default).ReturnsForAnyArgs((long?)null, (long?)null, CUSTOMER_ID);
        _billing.CreateCustomerAsync(default!, default).ThrowsAsyncForAnyArgs(_referenceTaken);
        _billing.CreateSubscriptionAsync(default, default!, default!, default).ReturnsForAnyArgs(Subscription(1));

        await _service.SubscribeAsync(USER, "pro");

        await ReceivedCreate(PRO_REFERENCE);
    }

    [Fact]
    public async Task PassesOnOtherRejectionsWithoutLookingForASubscription()
    {
        _billing.CreateSubscriptionAsync(default, default!, default!, default)
            .ThrowsAsyncForAnyArgs(new BillingRejectedException(new[] { "Nope." }));

        await Assert.ThrowsAsync<BillingRejectedException>(() => _service.SubscribeAsync(USER, "pro"));

        await _billing.DidNotReceiveWithAnyArgs().FindSubscriptionAsync(default!, default);
    }

    [Fact]
    public async Task RefusesPlanThatNeedsPaymentMethodWithoutCreatingCustomer()
    {
        _billing.FindCustomerIdAsync(CUSTOMER_REFERENCE, default).Returns((long?)null);

        await Assert.ThrowsAsync<PaymentMethodRequiredException>(() => _service.SubscribeAsync(USER, "card-only"));

        await _billing.DidNotReceiveWithAnyArgs().CreateCustomerAsync(default!, default);
    }

    [Fact]
    public async Task RefusesUnknownPlanAndUnknownUser()
    {
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() => _service.SubscribeAsync(USER, "nope"));
        await Assert.ThrowsAsync<SubscriberNotFoundException>(() => _service.SubscribeAsync("ghost", "pro"));
    }

    [Theory]
    [InlineData("active", false, true)]
    [InlineData("active", true, false)]
    [InlineData("canceled", false, false)]
    public void HasNextBillingDateOnlyWhileBillingContinues(string state, bool cancelAtEndOfPeriod, bool expected)
    {
        var subscription = Subscription(1, state) with { CancelAtEndOfPeriod = cancelAtEndOfPeriod };

        Assert.Equal(expected, subscription.NextBillingDate != null);
    }
}

using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using NSubstitute.ReturnsExtensions;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class Subscribe
{
    private const string USER = "shopper@example.com";
    private const string PLAN = "pro";
    private const long CUSTOMER_ID = 42;

    private static readonly string _customerReference = BillingReferences.ForCustomer(USER);
    private static readonly string _firstReference = $"{_customerReference}-{PLAN}-1";

    private readonly IBillingGateway _billing = Substitute.For<IBillingGateway>();
    private readonly ISubscriberDirectory _subscribers = Substitute.For<ISubscriberDirectory>();
    private readonly SubscriptionService _service;

    public Subscribe()
    {
        _subscribers.FindByUserNameAsync(USER).Returns(new Subscriber(USER, USER));
        _billing.ListPlansAsync(default).ReturnsForAnyArgs(new[]
        {
            new SubscriptionPlan(PLAN, "Pro", null, 299m, "USD", 1, "month", RequiresPaymentMethod: false),
            new SubscriptionPlan("card", "Card", null, 10m, "USD", 1, "month", RequiresPaymentMethod: true)
        });
        _billing.FindCustomerIdAsync(_customerReference, default).ReturnsForAnyArgs(CUSTOMER_ID);
        GivenSubscriptions();
        _service = new SubscriptionService(_billing, _subscribers, Substitute.For<IAppLogger<SubscriptionService>>());
    }

    private static Subscription Sub(long id, string state = "active", string? reference = null, string plan = PLAN)
        => new() { Id = id, State = state, Reference = reference, PlanHandle = plan };

    private void GivenSubscriptions(params Subscription[] subscriptions)
        => _billing.ListSubscriptionsAsync(default, default).ReturnsForAnyArgs(subscriptions);

    private Task<Subscription> CreateCall(string reference) => _billing.CreateSubscriptionAsync(CUSTOMER_ID, PLAN, reference, Arg.Any<CancellationToken>());

    private Task AssertNothingCreated() => _billing.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default, default!, default!, default);

    [Fact]
    public async Task CreatesCustomerAndSubscriptionForNewShopper()
    {
        _billing.FindCustomerIdAsync(default!, default).ReturnsNullForAnyArgs();
        _billing.CreateCustomerAsync(Arg.Any<Subscriber>(), _customerReference, Arg.Any<CancellationToken>()).Returns(CUSTOMER_ID);
        CreateCall(_firstReference).Returns(Sub(1));

        var result = await _service.SubscribeAsync(USER, PLAN);

        Assert.True(result.Created);
        Assert.Equal(1, result.Subscription.Id);
    }

    [Theory]
    [InlineData("active")]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    [InlineData("some_future_state")]
    public async Task ReturnsCurrentSubscriptionInsteadOfCreatingAnother(string state)
    {
        GivenSubscriptions(Sub(7, state));

        var result = await _service.SubscribeAsync(USER, "PRO");

        Assert.False(result.Created);
        Assert.Equal(7, result.Subscription.Id);
        await AssertNothingCreated();
    }

    [Fact]
    public async Task IgnoresSubscriptionsToOtherPlans()
    {
        GivenSubscriptions(Sub(7, plan: "basic"));
        CreateCall(_firstReference).Returns(Sub(8));

        Assert.True((await _service.SubscribeAsync(USER, PLAN)).Created);
    }

    [Fact]
    public async Task UsesNextReferenceWhenResubscribingAfterCancellation()
    {
        // Number 1 has been purged: the next must follow the highest, not the count.
        GivenSubscriptions(Sub(7, "canceled", $"{_customerReference}-{PLAN}-2"));
        CreateCall($"{_customerReference}-{PLAN}-3").Returns(Sub(8));

        Assert.Equal(8, (await _service.SubscribeAsync(USER, PLAN)).Subscription.Id);
    }

    public static TheoryData<BillingException> AmbiguousFailures => new()
    {
        new BillingRejectedException("Reference: must be unique - that value has been taken."),
        new BillingConflictException(),
        new BillingOutcomeUnknownException()
    };

    [Theory]
    [MemberData(nameof(AmbiguousFailures))]
    public async Task ReturnsCompetingSubscriptionWhenCreateFails(BillingException failure)
    {
        CreateCall(_firstReference).ThrowsAsync(failure);
        _billing.FindSubscriptionAsync(_firstReference, Arg.Any<CancellationToken>()).Returns(Sub(9));

        Assert.Equal(9, (await _service.SubscribeAsync(USER, PLAN)).Subscription.Id);
        await _billing.ReceivedWithAnyArgs(1).CreateSubscriptionAsync(default, default!, default!, default);
    }

    [Fact]
    public async Task WaitsForCompetingRequestStillInProgress()
    {
        CreateCall(_firstReference).ThrowsAsync(new BillingConflictException());
        _billing.FindSubscriptionAsync(_firstReference, Arg.Any<CancellationToken>()).Returns(null, Sub(9));

        Assert.Equal(9, (await _service.SubscribeAsync(USER, PLAN)).Subscription.Id);
    }

    [Fact]
    public async Task ReportsRejectionWhenNoSubscriptionExists()
    {
        CreateCall(_firstReference).ThrowsAsync(new BillingRejectedException("nope"));
        _billing.FindSubscriptionAsync(default!, default).ReturnsNullForAnyArgs();

        var ex = await Assert.ThrowsAsync<BillingRejectedException>(() => _service.SubscribeAsync(USER, PLAN));
        Assert.Equal("nope", ex.Message);
    }

    [Theory]
    [MemberData(nameof(AmbiguousFailures))]
    public async Task UsesCompetingCustomerWhenCreateFails(BillingException failure)
    {
        _billing.FindCustomerIdAsync(default!, default).ReturnsForAnyArgs((long?)null, CUSTOMER_ID);
        _billing.CreateCustomerAsync(default!, default!, default).ThrowsAsyncForAnyArgs(failure);
        CreateCall(_firstReference).Returns(Sub(1));

        Assert.Equal(1, (await _service.SubscribeAsync(USER, PLAN)).Subscription.Id);
    }

    [Fact]
    public async Task ReturnsSubscriptionCreatedByWhoeverWonTheCustomerRace()
    {
        _billing.FindCustomerIdAsync(default!, default).ReturnsForAnyArgs((long?)null, CUSTOMER_ID);
        _billing.CreateCustomerAsync(default!, default!, default).ThrowsAsyncForAnyArgs(new BillingRejectedException("taken"));
        GivenSubscriptions(Sub(5, reference: _firstReference));

        var result = await _service.SubscribeAsync(USER, PLAN);

        Assert.Equal(5, result.Subscription.Id);
        Assert.False(result.Created);
        await AssertNothingCreated();
    }

    [Fact]
    public async Task RejectsUnknownPlan()
    {
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() => _service.SubscribeAsync(USER, "nope"));
        await AssertNothingCreated();
    }

    [Fact]
    public async Task RejectsPlanRequiringPaymentMethodBeforeCreatingCustomer()
    {
        _billing.FindCustomerIdAsync(default!, default).ReturnsNullForAnyArgs();

        await Assert.ThrowsAsync<BillingRejectedException>(() => _service.SubscribeAsync(USER, "card"));
        await _billing.DidNotReceiveWithAnyArgs().CreateCustomerAsync(default!, default!, default);
    }

    [Theory]
    [InlineData("ghost@example.com")]
    [InlineData("")]
    public async Task RejectsUnknownUser(string userName)
    {
        await Assert.ThrowsAsync<SubscriberNotFoundException>(() => _service.SubscribeAsync(userName, PLAN));
    }
}

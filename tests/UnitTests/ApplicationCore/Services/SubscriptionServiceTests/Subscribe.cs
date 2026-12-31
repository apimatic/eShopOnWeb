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
    private const string UserName = "Shopper@Example.com";
    private const string CustomerReference = "eshopweb:shopper@example.com";
    private const string Plan = "pro";
    private const string FirstReference = "eshopweb:42:pro:1";

    private readonly IBillingGateway _gateway = Substitute.For<IBillingGateway>();
    private readonly IUserEmailProvider _emails = Substitute.For<IUserEmailProvider>();
    private readonly SubscriptionService _service;

    public Subscribe()
    {
        _gateway.FindPlanAsync(Plan, Arg.Any<CancellationToken>())
            .Returns(new SubscriptionPlan { Handle = Plan, Name = "Pro", IntervalUnit = "month", Interval = 1 });
        _gateway.FindCustomerAsync(CustomerReference, Arg.Any<CancellationToken>())
            .Returns(new BillingCustomer(42, CustomerReference));
        GivenSubscriptions();
        _gateway.CreateSubscriptionAsync(42, Plan, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => NewSubscription(1, reference: call.ArgAt<string>(2)));
        _service = new SubscriptionService(_gateway, _emails, Substitute.For<IAppLogger<SubscriptionService>>(), new InstantTimeProvider());
    }

    [Fact]
    public async Task CreatesSubscriptionForExistingCustomer()
    {
        var result = await _service.SubscribeAsync(UserName, Plan);

        Assert.True(result.Created);
        Assert.Equal(FirstReference, result.Subscription.Reference);
        await _gateway.DidNotReceive().CreateCustomerAsync(Arg.Any<NewBillingCustomer>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("shopper+news@example.com", "shopper+news")]
    [InlineData(null, "Shopper")]
    public async Task CreatesCustomerWhenMissing(string? email, string expectedFirstName)
    {
        _emails.GetEmailAsync(UserName).Returns(email);
        _gateway.FindCustomerAsync(CustomerReference, Arg.Any<CancellationToken>()).Returns((BillingCustomer?)null);
        _gateway.CreateCustomerAsync(Arg.Any<NewBillingCustomer>(), Arg.Any<CancellationToken>())
            .Returns(new BillingCustomer(42, CustomerReference));

        var result = await _service.SubscribeAsync(UserName, Plan);

        Assert.True(result.Created);
        await _gateway.Received(1).CreateCustomerAsync(
            Arg.Is<NewBillingCustomer>(c => c.Reference == CustomerReference && c.Email == (email ?? UserName) && c.FirstName == expectedFirstName),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UsesCustomerCreatedConcurrently()
    {
        _gateway.FindCustomerAsync(CustomerReference, Arg.Any<CancellationToken>())
            .Returns(null, null, new BillingCustomer(42, CustomerReference));
        _gateway.CreateCustomerAsync(Arg.Any<NewBillingCustomer>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new BillingWriteUnconfirmedException());

        var result = await _service.SubscribeAsync(UserName, Plan);

        Assert.True(result.Created);
    }

    [Theory]
    [InlineData("active")]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    public async Task ReturnsExistingSubscriptionThatHasNotEnded(string state)
    {
        GivenSubscriptions(NewSubscription(7, state));

        var result = await _service.SubscribeAsync(UserName, Plan);

        Assert.False(result.Created);
        Assert.Equal(7, result.Subscription.Id);
        await AssertNothingCreated();
    }

    [Fact]
    public async Task IgnoresSubscriptionToOtherPlan()
    {
        GivenSubscriptions(NewSubscription(7) with { PlanHandle = "basic" });

        var result = await _service.SubscribeAsync(UserName, Plan);

        Assert.True(result.Created);
    }

    [Fact]
    public async Task UsesFreshReferenceAfterEndedSubscriptions()
    {
        GivenSubscriptions(
            NewSubscription(7, "canceled", "eshopweb:42:pro:9"),
            NewSubscription(8, "expired", "eshopweb:42:pro:10"),
            NewSubscription(9, "canceled", "something else"));

        var result = await _service.SubscribeAsync(UserName, Plan);

        Assert.True(result.Created);
        Assert.Equal("eshopweb:42:pro:11", result.Subscription.Reference);
    }

    [Fact]
    public async Task FindsSubscriptionWhoseCreationWasUnconfirmed()
    {
        GivenUnconfirmedCreation();
        _gateway.FindSubscriptionAsync(FirstReference, Arg.Any<CancellationToken>()).Returns(null, NewSubscription(7, "pending"), NewSubscription(7));

        var result = await _service.SubscribeAsync(UserName, Plan);

        Assert.False(result.Created);
        Assert.Equal(7, result.Subscription.Id);
        Assert.Equal("active", result.Subscription.State);
    }

    [Fact]
    public async Task WaitsForExistingSubscriptionThatIsStillBeingCreated()
    {
        GivenSubscriptions(NewSubscription(7, "pending", FirstReference));
        _gateway.FindSubscriptionAsync(FirstReference, Arg.Any<CancellationToken>())
            .Returns(NewSubscription(7, "pending"), NewSubscription(7));

        var result = await _service.SubscribeAsync(UserName, Plan);

        Assert.False(result.Created);
        Assert.Equal("active", result.Subscription.State);
        await AssertNothingCreated();
    }

    [Fact]
    public async Task ReportsCreationThatStaysUnconfirmed()
    {
        GivenUnconfirmedCreation();
        _gateway.FindSubscriptionAsync(FirstReference, Arg.Any<CancellationToken>()).Returns((CustomerSubscription?)null);

        await Assert.ThrowsAsync<BillingWriteUnconfirmedException>(() => _service.SubscribeAsync(UserName, Plan));
        await _gateway.Received(1).CreateSubscriptionAsync(42, Plan, FirstReference, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RejectsUnknownPlan()
    {
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() => _service.SubscribeAsync(UserName, "nope"));
        await AssertNothingCreated();
    }

    [Fact]
    public async Task RejectsPlanThatRequiresPaymentMethod()
    {
        _gateway.FindPlanAsync(Plan, Arg.Any<CancellationToken>())
            .Returns(new SubscriptionPlan { Handle = Plan, Name = "Pro", IntervalUnit = "month", RequiresPaymentMethod = true });

        await Assert.ThrowsAsync<PaymentMethodRequiredException>(() => _service.SubscribeAsync(UserName, Plan));
        await AssertNothingCreated();
    }

    [Fact]
    public async Task CreatesOneSubscriptionForConcurrentRequests()
    {
        _gateway.CreateSubscriptionAsync(42, Plan, FirstReference, Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            await Task.Delay(50);
            var subscription = NewSubscription(7, reference: FirstReference);
            GivenSubscriptions(subscription);
            return subscription;
        });

        var results = await Task.WhenAll(Enumerable.Range(0, 10)
            .Select(i => _service.SubscribeAsync(i % 2 == 0 ? UserName : UserName.ToUpperInvariant(), Plan)));

        Assert.Single(results, r => r.Created);
        Assert.All(results, r => Assert.Equal(7, r.Subscription.Id));
        await _gateway.Received(1).CreateSubscriptionAsync(42, Plan, Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("active", false, true)]
    [InlineData("active", true, false)]
    [InlineData("canceled", false, false)]
    public void HasNextBillingDateOnlyWhenItWillBeBilled(string state, bool cancelAtEndOfPeriod, bool expected)
    {
        var subscription = NewSubscription(1, state) with
        {
            CancelAtEndOfPeriod = cancelAtEndOfPeriod,
            NextAssessmentAt = DateTimeOffset.UnixEpoch
        };

        Assert.Equal(expected, subscription.NextBillingAt.HasValue);
    }

    private void GivenSubscriptions(params CustomerSubscription[] subscriptions) =>
        _gateway.ListSubscriptionsAsync(42, Arg.Any<CancellationToken>()).Returns(subscriptions);

    private void GivenUnconfirmedCreation() =>
        _gateway.CreateSubscriptionAsync(42, Plan, FirstReference, Arg.Any<CancellationToken>())
            .ThrowsAsync(new BillingWriteUnconfirmedException());

    private async Task AssertNothingCreated()
    {
        await _gateway.DidNotReceive().CreateCustomerAsync(Arg.Any<NewBillingCustomer>(), Arg.Any<CancellationToken>());
        await _gateway.DidNotReceive().CreateSubscriptionAsync(Arg.Any<long>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    private static CustomerSubscription NewSubscription(long id, string state = "active", string? reference = null) =>
        new() { Id = id, State = state, PlanHandle = Plan, Reference = reference };

    // Fires timers at once so that waiting for a confirmation takes no time.
    private class InstantTimeProvider : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            System.CreateTimer(callback, state, dueTime == Timeout.InfiniteTimeSpan ? dueTime : TimeSpan.Zero, period);
    }
}

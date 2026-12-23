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
    private const string USER = "shopper@example.com";
    private const string PLAN = "gold";
    private const long CUSTOMER_ID = 42;

    private readonly Subscriber _subscriber = new(USER, USER);
    private readonly IBillingGateway _gateway = Substitute.For<IBillingGateway>();
    private readonly ISubscriberDirectory _directory = Substitute.For<ISubscriberDirectory>();
    private readonly SubscriptionService _service;

    public Subscribe()
    {
        _directory.FindAsync(USER).Returns(_subscriber);
        _gateway.FindPlanAsync(PLAN).Returns(Plan());
        _gateway.FindCustomerIdAsync(_subscriber.CustomerReference).Returns(CUSTOMER_ID);
        _gateway.ListSubscriptionsAsync(CUSTOMER_ID).Returns(Array.Empty<CustomerSubscription>());
        _gateway.CreateSubscriptionAsync(CUSTOMER_ID, PLAN, Arg.Any<string>())
            .Returns(call => Subscription(reference: call.ArgAt<string>(2)));
        _service = new SubscriptionService(_gateway, _directory, Substitute.For<IAppLogger<SubscriptionService>>());
    }

    private string Reference(int sequence) => $"{_subscriber.CustomerReference}:{PLAN}:{sequence}";

    private static SubscriptionPlan Plan(bool requiresPaymentMethod = false) =>
        new(PLAN, "Gold", null, 10m, "USD", 1, "month") { RequiresPaymentMethod = requiresPaymentMethod };

    private static CustomerSubscription Subscription(string state = "active", string? reference = null, string plan = PLAN) =>
        new(1, reference, plan, "Gold", 10m, "USD", 1, "month", state, DateTimeOffset.UtcNow.AddMonths(1), DateTimeOffset.UtcNow, false);

    private static BillingRequestRejectedException DuplicateReference() => new("taken") { IsDuplicateReference = true };

    private Task AssertSubscriptionsCreated(int count) =>
        _gateway.Received(count).CreateSubscriptionAsync(Arg.Any<long>(), Arg.Any<string>(), Arg.Any<string>());

    [Fact]
    public async Task CreatesCustomerAndSubscriptionForNewSubscriber()
    {
        _gateway.FindCustomerIdAsync(_subscriber.CustomerReference).Returns((long?)null);
        _gateway.CreateCustomerAsync(_subscriber).Returns(CUSTOMER_ID);

        var result = await _service.SubscribeAsync(USER, PLAN);

        Assert.True(result.Created);
        Assert.Equal(Reference(1), result.Subscription.Reference);
        await _gateway.Received(1).CreateCustomerAsync(_subscriber);
        await AssertSubscriptionsCreated(1);
    }

    [Theory]
    [InlineData("active")]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    [InlineData("a_state_added_later")]
    public async Task ReturnsExistingSubscriptionWhenItHasNotEnded(string state)
    {
        _gateway.ListSubscriptionsAsync(CUSTOMER_ID).Returns(new[] { Subscription(state) });

        var result = await _service.SubscribeAsync(USER, PLAN);

        Assert.False(result.Created);
        await _gateway.DidNotReceive().CreateCustomerAsync(Arg.Any<Subscriber>());
        await AssertSubscriptionsCreated(0);
    }

    [Theory]
    [InlineData("canceled")]
    [InlineData("expired")]
    public async Task ResubscribesWithFreshReferenceWhenPreviousSubscriptionEnded(string state)
    {
        _gateway.ListSubscriptionsAsync(CUSTOMER_ID).Returns(new[] { Subscription(state, Reference(1)) });

        var result = await _service.SubscribeAsync(USER, PLAN);

        Assert.True(result.Created);
        Assert.Equal(Reference(2), result.Subscription.Reference);
    }

    [Fact]
    public async Task IgnoresSubscriptionsToOtherPlans()
    {
        _gateway.ListSubscriptionsAsync(CUSTOMER_ID).Returns(new[] { Subscription(plan: "silver") });

        var result = await _service.SubscribeAsync(USER, PLAN);

        Assert.True(result.Created);
    }

    [Fact]
    public async Task ReturnsWinnersSubscriptionWhenConcurrentRequestCreatedItFirst()
    {
        _gateway.ListSubscriptionsAsync(CUSTOMER_ID).Returns(
            Array.Empty<CustomerSubscription>(),
            new[] { Subscription("pending", Reference(1)) },
            new[] { Subscription("active", Reference(1)) });
        _gateway.CreateSubscriptionAsync(CUSTOMER_ID, PLAN, Reference(1)).ThrowsAsync(DuplicateReference());

        var result = await _service.SubscribeAsync(USER, PLAN);

        Assert.False(result.Created);
        Assert.Equal("active", result.Subscription.State);
        await AssertSubscriptionsCreated(1);
    }

    [Fact]
    public async Task UsesWinnersCustomerWhenConcurrentRequestCreatedItFirst()
    {
        _gateway.FindCustomerIdAsync(_subscriber.CustomerReference).Returns(null, CUSTOMER_ID);
        _gateway.CreateCustomerAsync(_subscriber).ThrowsAsync(DuplicateReference());

        var result = await _service.SubscribeAsync(USER, PLAN);

        Assert.True(result.Created);
        await _gateway.Received(1).CreateCustomerAsync(_subscriber);
    }

    [Fact]
    public async Task FindsSubscriptionWhoseCreationResponseWasLost()
    {
        _gateway.ListSubscriptionsAsync(CUSTOMER_ID).Returns(
            Array.Empty<CustomerSubscription>(), new[] { Subscription(reference: Reference(1)) });
        _gateway.CreateSubscriptionAsync(CUSTOMER_ID, PLAN, Reference(1))
            .ThrowsAsync(new BillingProviderException("timeout") { IsTransient = true, IsOutcomeUnknown = true });

        var result = await _service.SubscribeAsync(USER, PLAN);

        Assert.Equal(Reference(1), result.Subscription.Reference);
        await AssertSubscriptionsCreated(1);
    }

    [Fact]
    public async Task RetriesUnknownOutcomeOnceWithSameReferenceThenGivesUp()
    {
        _gateway.CreateSubscriptionAsync(CUSTOMER_ID, PLAN, Reference(1))
            .ThrowsAsync(new BillingProviderException("timeout") { IsTransient = true, IsOutcomeUnknown = true });

        await Assert.ThrowsAsync<BillingProviderException>(() => _service.SubscribeAsync(USER, PLAN));

        await _gateway.Received(2).CreateSubscriptionAsync(CUSTOMER_ID, PLAN, Reference(1));
    }

    [Fact]
    public async Task DoesNotRetryRejection()
    {
        _gateway.CreateSubscriptionAsync(CUSTOMER_ID, PLAN, Reference(1)).ThrowsAsync(new BillingRequestRejectedException("no"));

        await Assert.ThrowsAsync<BillingRequestRejectedException>(() => _service.SubscribeAsync(USER, PLAN));

        await AssertSubscriptionsCreated(1);
    }

    [Fact]
    public async Task CreatesNothingWhenPlanIsUnknown()
    {
        _gateway.FindPlanAsync(PLAN).Returns((SubscriptionPlan?)null);
        _gateway.FindCustomerIdAsync(_subscriber.CustomerReference).Returns((long?)null);

        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() => _service.SubscribeAsync(USER, PLAN));

        await _gateway.DidNotReceive().CreateCustomerAsync(Arg.Any<Subscriber>());
    }

    [Fact]
    public async Task CreatesNothingWhenPlanRequiresPaymentMethod()
    {
        _gateway.FindPlanAsync(PLAN).Returns(Plan(requiresPaymentMethod: true));

        await Assert.ThrowsAsync<PaymentMethodRequiredException>(() => _service.SubscribeAsync(USER, PLAN));

        await AssertSubscriptionsCreated(0);
    }

    [Fact]
    public async Task ThrowsWhenUserNoLongerExists()
    {
        _directory.FindAsync(USER).Returns((Subscriber?)null);

        await Assert.ThrowsAsync<SubscriberNotFoundException>(() => _service.SubscribeAsync(USER, PLAN));
    }

    [Fact]
    public void CustomerReferenceIsStableAndContainsNoPersonalData()
    {
        var reference = new Subscriber("  Shopper@Example.com ", "other@example.com").CustomerReference;

        Assert.Equal(_subscriber.CustomerReference, reference);
        Assert.DoesNotContain("shopper", reference);
        Assert.NotEqual(new Subscriber("someone@example.com", USER).CustomerReference, reference);
    }

    [Fact]
    public void NextBillingDateIsOnlyReportedWhenBillingWillContinue()
    {
        Assert.NotNull(Subscription().NextBillingDate);
        Assert.Null(Subscription("canceled").NextBillingDate);
        Assert.Null((Subscription() with { CancelAtEndOfPeriod = true }).NextBillingDate);
    }
}

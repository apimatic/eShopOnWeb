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
    private const string USER = "Shopper@Example.com";
    private const string CUSTOMER_REFERENCE = "eshop:shopper@example.com";
    private const string FIRST_REFERENCE = "eshop:shopper@example.com:gold:1";
    private const string SECOND_REFERENCE = "eshop:shopper@example.com:gold:2";

    private readonly ISubscriptionBillingGateway _billing = Substitute.For<ISubscriptionBillingGateway>();
    private readonly IUserEmailLookup _emails = Substitute.For<IUserEmailLookup>();
    private readonly BillingCustomer _customer = new(7, CUSTOMER_REFERENCE);

    public Subscribe()
    {
        _billing.ListPlansAsync(default).ReturnsForAnyArgs(new[]
        {
            new SubscriptionPlan { Handle = "gold", Name = "Gold", Price = 10 },
            new SubscriptionPlan { Handle = "card-only", Name = "Card Only", Price = 10, RequiresPaymentMethod = true }
        });
        _billing.ListSubscriptionsAsync(default).ReturnsForAnyArgs(Array.Empty<PlanSubscription>());
        _emails.FindEmailAsync(USER).Returns("billing@example.com");
    }

    private SubscriptionService Service => new(_billing, _emails, Substitute.For<IAppLogger<SubscriptionService>>());

    private static PlanSubscription Subscription(long id, string reference, string state = "active", string plan = "gold") =>
        new() { Id = id, CustomerId = 7, Reference = reference, State = state, PlanHandle = plan };

    private void GivenCustomerWith(params PlanSubscription[] subscriptions)
    {
        _billing.FindCustomerAsync(CUSTOMER_REFERENCE).Returns(_customer);
        _billing.ListSubscriptionsAsync(7).Returns(subscriptions);
    }

    [Fact]
    public async Task CreatesCustomerAndSubscriptionForNewUser()
    {
        _billing.CreateCustomerAsync(default!).ReturnsForAnyArgs(_customer);
        _billing.CreateSubscriptionAsync(7, "gold", FIRST_REFERENCE).Returns(Subscription(1, FIRST_REFERENCE));

        var result = await Service.SubscribeAsync(USER, "GOLD");

        Assert.False(result.AlreadyExisted);
        Assert.Equal(1, result.Subscription.Id);
        await _billing.Received(1).CreateCustomerAsync(new NewBillingCustomer(CUSTOMER_REFERENCE, "billing", "Shopper", "billing@example.com"));
    }

    [Theory]
    [InlineData("active")]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    [InlineData("some_future_state")]
    public async Task ReturnsExistingSubscriptionWithoutCreating(string state)
    {
        GivenCustomerWith(Subscription(1, "created-elsewhere", state));

        var result = await Service.SubscribeAsync(USER, "gold");

        Assert.True(result.AlreadyExisted);
        Assert.Equal(1, result.Subscription.Id);
        await _billing.DidNotReceiveWithAnyArgs().CreateCustomerAsync(default!);
        await _billing.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default, default!, default!);
    }

    [Fact]
    public async Task ReplacesEndedSubscriptionUsingNextReference()
    {
        GivenCustomerWith(Subscription(1, FIRST_REFERENCE, "canceled"));
        _billing.CreateSubscriptionAsync(7, "gold", SECOND_REFERENCE).Returns(Subscription(2, SECOND_REFERENCE));

        var result = await Service.SubscribeAsync(USER, "gold");

        Assert.False(result.AlreadyExisted);
        Assert.Equal(2, result.Subscription.Id);
    }

    [Fact]
    public async Task ReturnsWinnersRecordsWhenLosingRaces()
    {
        _billing.FindCustomerAsync(CUSTOMER_REFERENCE).Returns(null, _customer);
        _billing.CreateCustomerAsync(default!).ThrowsAsyncForAnyArgs(new BillingReferenceTakenException("Reference: taken"));
        _billing.CreateSubscriptionAsync(default, default!, default!).ThrowsAsyncForAnyArgs(new BillingReferenceTakenException("Reference: taken"));
        _billing.FindSubscriptionAsync(FIRST_REFERENCE).Returns(null, Subscription(1, FIRST_REFERENCE));

        var result = await Service.SubscribeAsync(USER, "gold");

        Assert.True(result.AlreadyExisted);
        Assert.Equal(1, result.Subscription.Id);
        await _billing.ReceivedWithAnyArgs(1).CreateSubscriptionAsync(default, default!, default!);
    }

    [Fact]
    public async Task WaitsForPendingSubscriptionToSettle()
    {
        GivenCustomerWith(Subscription(1, FIRST_REFERENCE, "pending"));
        _billing.FindSubscriptionAsync(FIRST_REFERENCE)
            .Returns(Subscription(1, FIRST_REFERENCE, "pending"), Subscription(1, FIRST_REFERENCE, "active"));

        var result = await Service.SubscribeAsync(USER, "gold");

        Assert.True(result.AlreadyExisted);
        Assert.Equal("active", result.Subscription.State);
    }

    [Fact]
    public async Task FindsSubscriptionCreatedDespiteTransientFailure()
    {
        GivenCustomerWith();
        _billing.CreateSubscriptionAsync(default, default!, default!).ThrowsAsyncForAnyArgs(new BillingProviderException("timeout", isTransient: true));
        _billing.FindSubscriptionAsync(FIRST_REFERENCE).Returns(Subscription(1, FIRST_REFERENCE));

        var result = await Service.SubscribeAsync(USER, "gold");

        Assert.Equal(1, result.Subscription.Id);
    }

    [Fact]
    public async Task MovesOnWhenReferenceIsHeldByUnusableSubscription()
    {
        GivenCustomerWith();
        _billing.CreateSubscriptionAsync(7, "gold", FIRST_REFERENCE).ThrowsAsync(new BillingReferenceTakenException("Reference: taken"));
        _billing.FindSubscriptionAsync(FIRST_REFERENCE).Returns(Subscription(1, FIRST_REFERENCE, plan: "silver"));
        _billing.CreateSubscriptionAsync(7, "gold", SECOND_REFERENCE).Returns(Subscription(2, SECOND_REFERENCE));

        var result = await Service.SubscribeAsync(USER, "gold");

        Assert.False(result.AlreadyExisted);
        Assert.Equal(2, result.Subscription.Id);
    }

    [Fact]
    public async Task DoesNotRetryRejectedOrPermanentlyFailedCreation()
    {
        GivenCustomerWith();
        _billing.CreateSubscriptionAsync(default, default!, default!).ThrowsAsyncForAnyArgs(new BillingRequestRejectedException("No"));
        await Assert.ThrowsAsync<BillingRequestRejectedException>(() => Service.SubscribeAsync(USER, "gold"));

        _billing.CreateSubscriptionAsync(default, default!, default!).ThrowsAsyncForAnyArgs(new BillingProviderException("401", isTransient: false));
        await Assert.ThrowsAsync<BillingProviderException>(() => Service.SubscribeAsync(USER, "gold"));

        await _billing.ReceivedWithAnyArgs(2).CreateSubscriptionAsync(default, default!, default!);
    }

    [Fact]
    public async Task RefusesUnknownPlanWithoutTouchingBillingRecords()
    {
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() => Service.SubscribeAsync(USER, "platinum"));
        await _billing.DidNotReceiveWithAnyArgs().CreateCustomerAsync(default!);
    }

    [Fact]
    public async Task RefusesPlanThatRequiresPaymentMethodWithoutTouchingBillingRecords()
    {
        await Assert.ThrowsAsync<BillingRequestRejectedException>(() => Service.SubscribeAsync(USER, "card-only"));
        await _billing.DidNotReceiveWithAnyArgs().CreateCustomerAsync(default!);
        await _billing.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default, default!, default!);
    }
}

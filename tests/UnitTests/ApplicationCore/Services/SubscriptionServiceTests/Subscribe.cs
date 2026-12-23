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
    private const string User = "shopper@example.com";
    private const string Plan = "gold";

    private static readonly string _customerReference = BillingReference.ForCustomer(User);
    private static readonly string _firstReference = $"{_customerReference}-{Plan}-1";
    private static readonly BillingCustomer _customer = new(7, _customerReference);

    private readonly IBillingGateway _gateway = Substitute.For<IBillingGateway>();
    private readonly SubscriptionService _service;

    public Subscribe()
    {
        _service = new SubscriptionService(_gateway, Substitute.For<IAppLogger<SubscriptionService>>());
        _gateway.ListPlansAsync().ReturnsForAnyArgs(new[] { NewPlan(Plan), NewPlan("card-only", requiresPaymentMethod: true) });
        _gateway.CreateCustomerAsync(default!).ReturnsForAnyArgs(_customer);
        _gateway.CreateSubscriptionAsync(default, default!, default!)
            .ReturnsForAnyArgs(call => NewSubscription(call.ArgAt<string>(2)));
    }

    private static SubscriptionPlan NewPlan(string handle, bool requiresPaymentMethod = false)
        => new(handle, handle, null, 1000, "USD", 1, "month", requiresPaymentMethod);

    private static CustomerSubscription NewSubscription(string reference, string state = "active", string plan = Plan)
        => new(1, reference, plan, plan, 1000, "USD", 1, "month", state, DateTimeOffset.UnixEpoch, false, DateTimeOffset.UnixEpoch);

    private void GivenCustomerWith(params CustomerSubscription[] subscriptions)
    {
        _gateway.FindCustomerAsync(_customerReference).Returns(_customer);
        _gateway.ListSubscriptionsAsync(_customer.Id).Returns(subscriptions);
    }

    [Fact]
    public async Task CreatesCustomerAndSubscriptionForNewUser()
    {
        var result = await _service.SubscribeAsync(User, User, Plan);

        Assert.True(result.Created);
        await _gateway.Received(1).CreateCustomerAsync(new NewBillingCustomer(_customerReference, "shopper", "Customer", User));
        await _gateway.Received(1).CreateSubscriptionAsync(_customer.Id, Plan, _firstReference);
    }

    [Theory]
    [InlineData("active")]
    [InlineData("trialing")]
    [InlineData("past_due")]
    [InlineData("unpaid")]
    [InlineData("on_hold")]
    public async Task ReturnsCurrentSubscriptionInsteadOfCreatingAnother(string state)
    {
        GivenCustomerWith(NewSubscription(_firstReference, state));

        var result = await _service.SubscribeAsync(User, User, Plan);

        Assert.False(result.Created);
        Assert.Equal(_firstReference, result.Subscription.Reference);
        await _gateway.DidNotReceiveWithAnyArgs().CreateCustomerAsync(default!);
        await _gateway.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default, default!, default!);
    }

    [Theory]
    [InlineData("canceled")]
    [InlineData("expired")]
    public async Task CreatesNewSubscriptionUnderNextReferenceOnceThePreviousOneEnded(string state)
    {
        GivenCustomerWith(NewSubscription(_firstReference, state));

        var result = await _service.SubscribeAsync(User, User, Plan);

        Assert.True(result.Created);
        await _gateway.Received(1).CreateSubscriptionAsync(_customer.Id, Plan, $"{_customerReference}-{Plan}-2");
    }

    [Fact]
    public async Task AllowsSubscribingToAnotherPlan()
    {
        GivenCustomerWith(NewSubscription("other", plan: "silver"));

        Assert.True((await _service.SubscribeAsync(User, User, Plan)).Created);
    }

    [Fact]
    public async Task UsesTheCustomerAConcurrentRequestCreated()
    {
        _gateway.FindCustomerAsync(_customerReference).Returns(null, _customer);
        _gateway.CreateCustomerAsync(default!).ThrowsAsyncForAnyArgs(new BillingRejectedException());

        await _service.SubscribeAsync(User, User, Plan);

        await _gateway.Received(1).CreateSubscriptionAsync(_customer.Id, Plan, _firstReference);
    }

    public static TheoryData<BillingException> AmbiguousFailures => new() { new BillingRejectedException(), new BillingUnavailableException() };

    [Theory]
    [MemberData(nameof(AmbiguousFailures))]
    public async Task ReturnsTheSubscriptionThatExistsDespiteAFailedCreate(BillingException failure)
    {
        GivenCustomerWith();
        _gateway.CreateSubscriptionAsync(default, default!, default!).ThrowsAsyncForAnyArgs(failure);
        _gateway.FindSubscriptionAsync(_firstReference).Returns(NewSubscription(_firstReference, "pending"), NewSubscription(_firstReference));

        var result = await _service.SubscribeAsync(User, User, Plan);

        Assert.False(result.Created);
        Assert.Equal("active", result.Subscription.State);
    }

    [Theory]
    [MemberData(nameof(AmbiguousFailures))]
    public async Task ReportsTheFailureWhenNothingWasCreated(BillingException failure)
    {
        GivenCustomerWith();
        _gateway.CreateSubscriptionAsync(default, default!, default!).ThrowsAsyncForAnyArgs(failure);

        Assert.Same(failure, await Assert.ThrowsAnyAsync<BillingException>(() => _service.SubscribeAsync(User, User, Plan)));
    }

    [Fact]
    public async Task RefusesUnknownPlanWithoutTouchingTheCustomer()
    {
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() => _service.SubscribeAsync(User, User, "nope"));

        await _gateway.DidNotReceiveWithAnyArgs().CreateCustomerAsync(default!);
    }

    [Fact]
    public async Task RefusesPlanThatNeedsAPaymentMethodWithoutCreatingACustomer()
    {
        await Assert.ThrowsAsync<PaymentMethodRequiredException>(() => _service.SubscribeAsync(User, User, "card-only"));

        await _gateway.DidNotReceiveWithAnyArgs().CreateCustomerAsync(default!);
    }

    [Fact]
    public async Task ListsNothingForUserUnknownToBilling()
    {
        Assert.Empty(await _service.ListSubscriptionsAsync(User));
    }

    [Fact]
    public void CustomerReferenceIgnoresCaseButSeparatesUsers()
    {
        Assert.Equal(_customerReference, BillingReference.ForCustomer(User.ToUpperInvariant()));
        Assert.NotEqual(_customerReference, BillingReference.ForCustomer("other@example.com"));
    }
}

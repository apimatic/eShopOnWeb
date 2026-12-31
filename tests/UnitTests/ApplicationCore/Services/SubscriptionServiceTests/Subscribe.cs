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
    private const string Plan = "gold";
    private const string CustomerReference = "eshopweb:shopper@example.com";
    private const string FirstReference = CustomerReference + ":gold:1";

    private readonly Subscriber _subscriber = new("Shopper@example.com", "shopper@example.com");
    private readonly BillingCustomer _customer = new(42, CustomerReference);
    private readonly IBillingGateway _gateway = Substitute.For<IBillingGateway>();
    private readonly SubscriptionService _service;

    public Subscribe()
    {
        _gateway.ListPlansAsync().Returns(new[] { new SubscriptionPlan(Plan, "Gold", null, 10m, "USD", 1, "month", false) });
        _gateway.FindCustomerAsync(CustomerReference).Returns(_customer);
        GivenSubscriptions();
        _service = new SubscriptionService(_gateway);
    }

    private void GivenSubscriptions(params PlanSubscription[] subscriptions)
        => _gateway.ListSubscriptionsAsync(_customer.Id).Returns(subscriptions);

    private static PlanSubscription Subscription(long id, string state = "active", string plan = Plan, string reference = FirstReference)
        => new() { Id = id, State = state, PlanHandle = plan, Reference = reference };

    [Fact]
    public async Task CreatesCustomerAndSubscriptionForNewUser()
    {
        _gateway.FindCustomerAsync(CustomerReference).Returns((BillingCustomer?)null);
        _gateway.CreateCustomerAsync(CustomerReference, _subscriber).Returns(_customer);
        _gateway.CreateSubscriptionAsync(FirstReference, _customer.Id, Plan).Returns(Subscription(1));

        var result = await _service.SubscribeAsync(_subscriber, Plan);

        Assert.True(result.WasCreated);
        Assert.Equal(1, result.Subscription.Id);
    }

    [Theory]
    [InlineData("active")]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    public async Task ReturnsExistingSubscriptionToSamePlan(string state)
    {
        GivenSubscriptions(Subscription(7, state));

        var result = await _service.SubscribeAsync(_subscriber, Plan);

        Assert.False(result.WasCreated);
        Assert.Equal(7, result.Subscription.Id);
        await _gateway.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default!, default, default!);
    }

    [Fact]
    public async Task WaitsForPendingSignupOfConcurrentRequest()
    {
        GivenSubscriptions(Subscription(7, "pending"));
        _gateway.FindSubscriptionAsync(FirstReference).Returns(Subscription(7, "pending"), Subscription(7));

        var result = await _service.SubscribeAsync(_subscriber, Plan);

        Assert.False(result.WasCreated);
        Assert.Equal("active", result.Subscription.State);
    }

    [Fact]
    public async Task CreatesSubscriptionWhenPendingSignupCameToNothing()
    {
        GivenSubscriptions(Subscription(7, "pending"));
        _gateway.FindSubscriptionAsync(FirstReference).Returns((PlanSubscription?)null);
        _gateway.CreateSubscriptionAsync(CustomerReference + ":gold:2", _customer.Id, Plan).Returns(Subscription(8));

        var result = await _service.SubscribeAsync(_subscriber, Plan);

        Assert.True(result.WasCreated);
        Assert.Equal(8, result.Subscription.Id);
    }

    [Fact]
    public async Task UsesFreshReferenceWhenPreviousSubscriptionEnded()
    {
        GivenSubscriptions(Subscription(1, "canceled"), Subscription(2, plan: "silver", reference: "other"));
        _gateway.CreateSubscriptionAsync(CustomerReference + ":gold:2", _customer.Id, Plan).Returns(Subscription(3));

        var result = await _service.SubscribeAsync(_subscriber, Plan);

        Assert.True(result.WasCreated);
        Assert.Equal(3, result.Subscription.Id);
    }

    [Fact]
    public async Task AdoptsCustomerCreatedConcurrently()
    {
        _gateway.FindCustomerAsync(CustomerReference).Returns(null, _customer);
        _gateway.CreateCustomerAsync(CustomerReference, _subscriber)
            .ThrowsAsync(new BillingRequestRejectedException(new[] { "Reference: must be unique" }));
        _gateway.CreateSubscriptionAsync(FirstReference, _customer.Id, Plan).Returns(Subscription(1));

        Assert.True((await _service.SubscribeAsync(_subscriber, Plan)).WasCreated);
    }

    public static TheoryData<Exception> CreateFailures => new()
    {
        new BillingRequestRejectedException(new[] { "Reference: must be unique" }),
        new BillingUnavailableException("timeout")
    };

    [Theory]
    [MemberData(nameof(CreateFailures))]
    public async Task AdoptsSubscriptionFoundAfterFailedCreate(Exception failure)
    {
        _gateway.CreateSubscriptionAsync(FirstReference, _customer.Id, Plan).ThrowsAsync(failure);
        _gateway.FindSubscriptionAsync(FirstReference).Returns(Subscription(9));

        var result = await _service.SubscribeAsync(_subscriber, Plan);

        Assert.False(result.WasCreated);
        Assert.Equal(9, result.Subscription.Id);
    }

    [Theory]
    [MemberData(nameof(CreateFailures))]
    public async Task SurfacesFailureWhenNothingWasCreated(Exception failure)
    {
        _gateway.CreateSubscriptionAsync(FirstReference, _customer.Id, Plan).ThrowsAsync(failure);
        _gateway.FindSubscriptionAsync(FirstReference).Returns((PlanSubscription?)null);

        var thrown = await Assert.ThrowsAnyAsync<Exception>(() => _service.SubscribeAsync(_subscriber, Plan));

        Assert.Same(failure, thrown);
        await _gateway.ReceivedWithAnyArgs(1).CreateSubscriptionAsync(default!, default, default!);
    }

    [Fact]
    public async Task RejectsUnknownPlanWithoutTouchingCustomer()
    {
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() => _service.SubscribeAsync(_subscriber, "nope"));

        await _gateway.DidNotReceiveWithAnyArgs().FindCustomerAsync(default!);
    }
}

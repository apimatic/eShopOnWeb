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
    private const long CUSTOMER_ID = 7;
    private const string CUSTOMER_REFERENCE = "eshop:shopper@example.com";
    private const string SUBSCRIPTION_REFERENCE = "eshop:shopper@example.com:pro";

    private readonly Shopper _shopper = new("Shopper@Example.com", "shopper@example.com");
    private readonly IBillingGateway _gateway = Substitute.For<IBillingGateway>();
    private readonly SubscriptionService _service;

    public Subscribe()
    {
        _service = new SubscriptionService(_gateway, Substitute.For<IAppLogger<SubscriptionService>>());
        _gateway.ListPlansAsync(default).ReturnsForAnyArgs(new[] { Plan("pro"), Plan("basic"), Plan("card-only", requiresPaymentMethod: true) });
        _gateway.FindCustomerAsync(CUSTOMER_REFERENCE, default).Returns(CUSTOMER_ID);
        _gateway.CreateCustomerAsync("", _shopper, default).ReturnsForAnyArgs(CUSTOMER_ID);
        GivenSubscriptions();
        _gateway.CreateSubscriptionAsync(default, "", "", default)
            .ReturnsForAnyArgs(call => Subscription(100, call.ArgAt<string>(1), reference: call.ArgAt<string>(2)));
    }

    [Fact]
    public async Task CreatesCustomerAndSubscriptionForNewShopper()
    {
        _gateway.FindCustomerAsync(CUSTOMER_REFERENCE, default).Returns((long?)null);

        var result = await _service.SubscribeAsync(_shopper, "pro");

        Assert.True(result.Created);
        await _gateway.Received(1).CreateCustomerAsync(CUSTOMER_REFERENCE, _shopper, Arg.Any<CancellationToken>());
        await _gateway.Received(1).CreateSubscriptionAsync(CUSTOMER_ID, "pro", SUBSCRIPTION_REFERENCE, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReusesExistingCustomer()
    {
        await _service.SubscribeAsync(_shopper, "pro");

        await _gateway.DidNotReceiveWithAnyArgs().CreateCustomerAsync("", _shopper, default);
    }

    [Theory]
    [InlineData("active")]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    [InlineData("unpaid")]
    public async Task ReturnsExistingSubscriptionThatHasNotEnded(string state)
    {
        GivenSubscriptions(Subscription(5, "pro", state));

        var result = await _service.SubscribeAsync(_shopper, "pro");

        Assert.False(result.Created);
        Assert.Equal(5, result.Subscription.Id);
        await _gateway.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default, "", "", default);
    }

    [Fact]
    public async Task SubscribesToAnotherPlanAlongsideExistingSubscription()
    {
        GivenSubscriptions(Subscription(5, "basic"));

        var result = await _service.SubscribeAsync(_shopper, "pro");

        Assert.True(result.Created);
    }

    [Fact]
    public async Task ResubscribesUnderNextFreeReferenceAfterSubscriptionsEnded()
    {
        GivenSubscriptions(
            Subscription(5, "pro", "canceled", SUBSCRIPTION_REFERENCE),
            Subscription(6, "pro", "expired", $"{SUBSCRIPTION_REFERENCE}:2"));

        var result = await _service.SubscribeAsync(_shopper, "pro");

        Assert.True(result.Created);
        Assert.Equal($"{SUBSCRIPTION_REFERENCE}:3", result.Subscription.Reference);
    }

    [Fact]
    public async Task AvoidsReferenceOfSubscriptionThatMovedToAnotherPlan()
    {
        GivenSubscriptions(Subscription(5, "basic", reference: SUBSCRIPTION_REFERENCE));

        var result = await _service.SubscribeAsync(_shopper, "pro");

        Assert.Equal($"{SUBSCRIPTION_REFERENCE}:2", result.Subscription.Reference);
    }

    [Fact]
    public async Task UsesCustomerCreatedByConcurrentRequest()
    {
        _gateway.FindCustomerAsync(CUSTOMER_REFERENCE, default).Returns(null, 8L);
        _gateway.CreateCustomerAsync("", _shopper, default).ThrowsAsyncForAnyArgs(new BillingRejectedException("taken"));

        await _service.SubscribeAsync(_shopper, "pro");

        await _gateway.Received(1).CreateSubscriptionAsync(8, "pro", SUBSCRIPTION_REFERENCE, Arg.Any<CancellationToken>());
    }

    [Theory]
    [MemberData(nameof(AmbiguousFailures))]
    public async Task ReturnsSubscriptionFoundAfterFailedCreate(BillingException failure)
    {
        GivenCreateSubscriptionFails(failure);
        _gateway.FindSubscriptionAsync(SUBSCRIPTION_REFERENCE, default).Returns(Subscription(9, "pro"));

        var result = await _service.SubscribeAsync(_shopper, "pro");

        Assert.False(result.Created);
        Assert.Equal(9, result.Subscription.Id);
    }

    [Theory]
    [MemberData(nameof(AmbiguousFailures))]
    public async Task ReportsOriginalFailureWhenNothingWasCreated(BillingException failure)
    {
        GivenCreateSubscriptionFails(failure);
        _gateway.FindSubscriptionAsync(SUBSCRIPTION_REFERENCE, default).Returns((BillingSubscription?)null);

        var thrown = await Assert.ThrowsAnyAsync<BillingException>(() => _service.SubscribeAsync(_shopper, "pro"));

        Assert.Same(failure, thrown);
    }

    [Fact]
    public async Task WaitsForSignupStartedByConcurrentRequest()
    {
        GivenCreateSubscriptionFails(new BillingRejectedException("taken"));
        _gateway.FindSubscriptionAsync(SUBSCRIPTION_REFERENCE, default).Returns(
            Subscription(9, "pro", "pending", SUBSCRIPTION_REFERENCE),
            Subscription(9, "pro", "active", SUBSCRIPTION_REFERENCE));

        var result = await _service.SubscribeAsync(_shopper, "pro");

        Assert.Equal("active", result.Subscription.State);
    }

    [Fact]
    public async Task ReportsFailureWhenSignupInProgressDisappears()
    {
        GivenSubscriptions(Subscription(9, "pro", "pending", SUBSCRIPTION_REFERENCE));
        _gateway.FindSubscriptionAsync(SUBSCRIPTION_REFERENCE, default).Returns((BillingSubscription?)null);

        await Assert.ThrowsAsync<BillingUnavailableException>(() => _service.SubscribeAsync(_shopper, "pro"));
    }

    [Fact]
    public async Task RejectsPlanOutsideCatalogWithoutCreatingAnything()
    {
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() => _service.SubscribeAsync(_shopper, "other"));

        await _gateway.DidNotReceiveWithAnyArgs().CreateCustomerAsync("", _shopper, default);
        await _gateway.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default, "", "", default);
    }

    [Fact]
    public async Task RejectsPlanThatRequiresPaymentMethodWithoutCreatingAnything()
    {
        _gateway.FindCustomerAsync(CUSTOMER_REFERENCE, default).Returns((long?)null);

        await Assert.ThrowsAsync<BillingRejectedException>(() => _service.SubscribeAsync(_shopper, "card-only"));

        await _gateway.DidNotReceiveWithAnyArgs().CreateCustomerAsync("", _shopper, default);
        await _gateway.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default, "", "", default);
    }

    public static TheoryData<BillingException> AmbiguousFailures() => new()
    {
        new BillingRejectedException("Reference: must be unique - that value has been taken."),
        new BillingUnavailableException("timeout")
    };

    private void GivenSubscriptions(params BillingSubscription[] subscriptions)
    {
        _gateway.ListSubscriptionsAsync(CUSTOMER_ID, default).ReturnsForAnyArgs(subscriptions);
    }

    private void GivenCreateSubscriptionFails(BillingException failure)
    {
        _gateway.CreateSubscriptionAsync(default, "", "", default).ThrowsAsyncForAnyArgs(failure);
    }

    private static SubscriptionPlan Plan(string handle, bool requiresPaymentMethod = false)
    {
        return new SubscriptionPlan(handle, handle, null, 10m, "USD", 1, "month", requiresPaymentMethod);
    }

    private static BillingSubscription Subscription(long id, string planHandle, string state = "active", string? reference = null)
    {
        return new BillingSubscription { Id = id, PlanHandle = planHandle, State = state, Reference = reference };
    }
}

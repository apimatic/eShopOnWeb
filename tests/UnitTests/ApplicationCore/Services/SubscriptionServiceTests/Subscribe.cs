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
    private const long CustomerId = 7;
    private const string CustomerReference = "eshoponweb:shopper@example.com";
    private const string FirstReference = "eshoponweb:7:pro";

    private readonly Subscriber _subscriber = new("Shopper@Example.com", "shopper@example.com");
    private readonly IBillingGateway _gateway = Substitute.For<IBillingGateway>();
    private readonly SubscriptionService _service;

    public Subscribe()
    {
        _service = new SubscriptionService(_gateway, Substitute.For<IAppLogger<SubscriptionService>>(), TimeSpan.Zero);
        _gateway.ListPlansAsync(default).ReturnsForAnyArgs(new[] { Plan("pro"), Plan("basic"), Plan("gold", requiresPaymentMethod: true) });
        _gateway.FindCustomerAsync(CustomerReference, default).ReturnsForAnyArgs(CustomerId);
        GivenSubscriptions();
    }

    [Fact]
    public async Task CreatesCustomerAndSubscriptionForNewSubscriber()
    {
        _gateway.FindCustomerAsync(CustomerReference, default).ReturnsForAnyArgs((long?)null);
        _gateway.CreateCustomerAsync(CustomerReference, _subscriber, default).Returns(CustomerId);
        _gateway.CreateSubscriptionAsync(FirstReference, CustomerId, "pro", default).Returns(Subscription(1));

        var result = await _service.SubscribeAsync(_subscriber, "pro");

        Assert.True(result.Created);
        Assert.Equal(1, result.Subscription.Id);
    }

    [Theory]
    [InlineData("active")]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    [InlineData("unpaid")]
    public async Task ReturnsExistingSubscriptionThatHasNotEnded(string state)
    {
        GivenSubscriptions(Subscription(1, state));

        var result = await _service.SubscribeAsync(_subscriber, "pro");

        Assert.False(result.Created);
        Assert.Equal(1, result.Subscription.Id);
        await _gateway.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default!, default, default!, default);
    }

    [Fact]
    public async Task UsesNewReferenceWhenPreviousSubscriptionEnded()
    {
        GivenSubscriptions(Subscription(1, "canceled"), Subscription(5, "expired"), Subscription(9, "active", "basic"));
        _gateway.CreateSubscriptionAsync($"{FirstReference}:after-5", CustomerId, "pro", default).Returns(Subscription(10));

        var result = await _service.SubscribeAsync(_subscriber, "pro");

        Assert.True(result.Created);
        Assert.Equal(10, result.Subscription.Id);
    }

    [Fact]
    public async Task ReturnsSubscriptionCreatedByCompetingRequest()
    {
        _gateway.CreateSubscriptionAsync(default!, default, default!, default).ThrowsAsyncForAnyArgs(Conflict());
        // Not visible at first, because the competing request is still being processed.
        _gateway.FindSubscriptionAsync(FirstReference, default).Returns(null, Subscription(1));

        var result = await _service.SubscribeAsync(_subscriber, "pro");

        Assert.False(result.Created);
        Assert.Equal(1, result.Subscription.Id);
    }

    [Fact]
    public async Task WaitsForCompetingSignupToComplete()
    {
        _gateway.CreateSubscriptionAsync(default!, default, default!, default).ThrowsAsyncForAnyArgs(Conflict());
        _gateway.FindSubscriptionAsync(FirstReference, default).Returns(Subscription(1, "pending"));
        _gateway.ListSubscriptionsAsync(CustomerId, default).ReturnsForAnyArgs(
            Array.Empty<CustomerSubscription>(), new[] { Subscription(1, "pending") }, new[] { Subscription(1) });

        var result = await _service.SubscribeAsync(_subscriber, "pro");

        Assert.False(result.Created);
        Assert.Equal("active", result.Subscription.State);
    }

    [Fact]
    public async Task SignsUpWhenCompetingSignupFails()
    {
        _gateway.ListSubscriptionsAsync(CustomerId, default).ReturnsForAnyArgs(
            new[] { Subscription(1, "pending") }, Array.Empty<CustomerSubscription>());
        _gateway.CreateSubscriptionAsync(FirstReference, CustomerId, "pro", default).Returns(Subscription(2));

        var result = await _service.SubscribeAsync(_subscriber, "pro");

        Assert.True(result.Created);
        Assert.Equal(2, result.Subscription.Id);
    }

    [Fact]
    public async Task ReturnsCustomerCreatedByCompetingRequest()
    {
        _gateway.FindCustomerAsync(CustomerReference, default).ReturnsForAnyArgs(null, null, CustomerId);
        _gateway.CreateCustomerAsync(default!, default!, default).ThrowsAsyncForAnyArgs(Conflict());
        _gateway.CreateSubscriptionAsync(FirstReference, CustomerId, "pro", default).Returns(Subscription(1));

        Assert.True((await _service.SubscribeAsync(_subscriber, "pro")).Created);
    }

    [Fact]
    public async Task ReturnsSubscriptionThatWasCreatedDespiteTimeout()
    {
        _gateway.CreateSubscriptionAsync(default!, default, default!, default).ThrowsAsyncForAnyArgs(new BillingOutcomeUnknownException());
        _gateway.FindSubscriptionAsync(FirstReference, default).Returns(Subscription(1));

        var result = await _service.SubscribeAsync(_subscriber, "pro");

        Assert.True(result.Created);
        Assert.Equal(1, result.Subscription.Id);
    }

    [Fact]
    public async Task DoesNotRepeatCreationWithUnknownOutcome()
    {
        _gateway.CreateSubscriptionAsync(default!, default, default!, default).ThrowsAsyncForAnyArgs(new BillingOutcomeUnknownException());
        _gateway.FindSubscriptionAsync(default!, default).ReturnsForAnyArgs((CustomerSubscription?)null);

        await Assert.ThrowsAsync<BillingOutcomeUnknownException>(() => _service.SubscribeAsync(_subscriber, "pro"));

        await _gateway.ReceivedWithAnyArgs(1).CreateSubscriptionAsync(default!, default, default!, default);
    }

    [Fact]
    public async Task GivesUpWhenConflictIsNeverResolved()
    {
        _gateway.CreateSubscriptionAsync(default!, default, default!, default).ThrowsAsyncForAnyArgs(Conflict());
        _gateway.FindSubscriptionAsync(default!, default).ReturnsForAnyArgs((CustomerSubscription?)null);

        await Assert.ThrowsAsync<BillingUnavailableException>(() => _service.SubscribeAsync(_subscriber, "pro"));
    }

    [Theory]
    [InlineData("unknown", typeof(SubscriptionPlanNotFoundException))]
    [InlineData("gold", typeof(PaymentMethodRequiredException))]
    public async Task CreatesNothingForPlanThatCannotBeSold(string planHandle, Type expectedException)
    {
        _gateway.FindCustomerAsync(CustomerReference, default).ReturnsForAnyArgs((long?)null);

        await Assert.ThrowsAsync(expectedException, () => _service.SubscribeAsync(_subscriber, planHandle));

        await _gateway.DidNotReceiveWithAnyArgs().CreateCustomerAsync(default!, default!, default);
        await _gateway.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default!, default, default!, default);
    }

    private void GivenSubscriptions(params CustomerSubscription[] subscriptions)
        => _gateway.ListSubscriptionsAsync(CustomerId, default).ReturnsForAnyArgs(subscriptions);

    private static BillingReferenceConflictException Conflict() => new(new[] { "Reference: must be unique - that value has been taken." });

    private static SubscriptionPlan Plan(string handle, bool requiresPaymentMethod = false)
        => new(handle, handle, null, 10m, "USD", 1, "month", requiresPaymentMethod);

    private static CustomerSubscription Subscription(long id, string state = "active", string planHandle = "pro")
        => new(id, planHandle, planHandle, 10m, "USD", 1, "month", state, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, false);
}

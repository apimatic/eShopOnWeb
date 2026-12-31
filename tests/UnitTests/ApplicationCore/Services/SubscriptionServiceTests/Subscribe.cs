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
    private const long CustomerId = 42;
    private readonly Subscriber _subscriber = new("Shopper@Example.com");
    private readonly SubscriptionPlan _plan = new(1, "gold", "Gold", null, 1000, "USD", 1, "month");
    private readonly IBillingGateway _billing = Substitute.For<IBillingGateway>();
    private readonly SubscriptionService _service;

    public Subscribe()
    {
        _service = new SubscriptionService(_billing, Substitute.For<IAppLogger<SubscriptionService>>());

        _billing.ListPlansAsync().Returns(new[] { _plan });
        _billing.FindCustomerAsync(_subscriber.Reference).Returns(new BillingCustomer(CustomerId));
        _billing.ListSubscriptionsAsync(CustomerId).Returns(Array.Empty<Subscription>());
        _billing.CreateSubscriptionAsync(CustomerId, "gold", Arg.Any<string>())
            .Returns(call => NewSubscription(call.ArgAt<string>(2)));
    }

    private static Subscription NewSubscription(string? reference, string state = "active", long planId = 1, string planHandle = "gold") =>
        new(100, reference, state, planId, planHandle, "Gold", 1000, "USD", 1, "month", null, null, DateTimeOffset.UtcNow.AddMonths(1), false);

    [Fact]
    public async Task ThrowsAndCreatesNothingForUnknownPlan()
    {
        await Assert.ThrowsAsync<PlanNotFoundException>(() => _service.SubscribeAsync(_subscriber, "silver"));

        await _billing.DidNotReceiveWithAnyArgs().CreateCustomerAsync(default!);
        await _billing.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default, default!, default!);
    }

    [Fact]
    public async Task CreatesCustomerWhenThereIsNone()
    {
        _billing.FindCustomerAsync(_subscriber.Reference).Returns((BillingCustomer?)null);
        _billing.CreateCustomerAsync(_subscriber).Returns(new BillingCustomer(CustomerId));

        var result = await _service.SubscribeAsync(_subscriber, "gold");

        Assert.True(result.Created);
        await _billing.Received(1).CreateCustomerAsync(_subscriber);
    }

    [Fact]
    public async Task UsesCustomerCreatedByConcurrentRequest()
    {
        _billing.FindCustomerAsync(_subscriber.Reference).Returns(null, null, new BillingCustomer(CustomerId));
        _billing.CreateCustomerAsync(_subscriber).ThrowsAsync(new BillingRejectedException(new[] { "taken" }, isDuplicateReference: true));

        var result = await _service.SubscribeAsync(_subscriber, "gold");

        Assert.True(result.Created);
    }

    [Theory]
    [InlineData("active")]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    public async Task ReturnsExistingSubscriptionThatHasNotEnded(string state)
    {
        var existing = NewSubscription("something-else", state);
        _billing.ListSubscriptionsAsync(CustomerId).Returns(new[] { existing });

        var result = await _service.SubscribeAsync(_subscriber, "GOLD");

        Assert.False(result.Created);
        Assert.Same(existing, result.Subscription);
        await _billing.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default, default!, default!);
    }

    [Fact]
    public async Task SubscribesAgainUnderNewReferenceAfterCancellation()
    {
        _billing.ListSubscriptionsAsync(CustomerId).Returns(new[] { NewSubscription("42:gold:1", "canceled") });

        var result = await _service.SubscribeAsync(_subscriber, "gold");

        Assert.True(result.Created);
        Assert.Equal("42:gold:2", result.Subscription.Reference);
    }

    [Fact]
    public async Task DoesNotTreatAnotherPlanAsTheSameSubscription()
    {
        _billing.ListSubscriptionsAsync(CustomerId).Returns(new[] { NewSubscription("42:silver:1", planId: 2, planHandle: "silver") });

        var result = await _service.SubscribeAsync(_subscriber, "gold");

        Assert.True(result.Created);
        Assert.Equal("42:gold:1", result.Subscription.Reference);
    }

    [Fact]
    public async Task ReturnsSubscriptionThatWasCreatedDespiteTimeout()
    {
        var existing = NewSubscription("42:gold:1");
        _billing.CreateSubscriptionAsync(CustomerId, "gold", "42:gold:1").ThrowsAsync(new BillingUnavailableException(isTransient: true));
        _billing.FindSubscriptionAsync("42:gold:1").Returns(null, existing);

        var result = await _service.SubscribeAsync(_subscriber, "gold");

        Assert.Same(existing, result.Subscription);
        await _billing.ReceivedWithAnyArgs(1).CreateSubscriptionAsync(default, default!, default!);
    }

    [Fact]
    public async Task PassesOnRejectionWhenNothingWasCreated()
    {
        _billing.CreateSubscriptionAsync(CustomerId, "gold", "42:gold:1").ThrowsAsync(new BillingRejectedException(new[] { "Payment profile: cannot be blank." }));
        _billing.FindSubscriptionAsync("42:gold:1").Returns((Subscription?)null);

        var exception = await Assert.ThrowsAsync<BillingRejectedException>(() => _service.SubscribeAsync(_subscriber, "gold"));

        Assert.Equal("Payment profile: cannot be blank.", exception.Message);
    }

    [Fact]
    public async Task ListsNothingForUserWithoutCustomer()
    {
        _billing.FindCustomerAsync(_subscriber.Reference).Returns((BillingCustomer?)null);

        Assert.Empty(await _service.GetSubscriptionsAsync(_subscriber));
    }

    [Fact]
    public void SubscriberReferenceIgnoresCaseOfUserName()
    {
        Assert.Equal(new Subscriber("shopper@example.com").Reference, _subscriber.Reference);
    }

    [Fact]
    public void NoNextBillingDateOnceCanceled()
    {
        Assert.NotNull(NewSubscription(null).NextBillingAt);
        Assert.Null(NewSubscription(null, "canceled").NextBillingAt);
        Assert.Null((NewSubscription(null) with { CancelAtEndOfPeriod = true }).NextBillingAt);
    }
}

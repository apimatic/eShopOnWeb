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
    private const string CUSTOMER_REFERENCE = "eshoponweb:shopper@example.com";
    private const long CUSTOMER_ID = 42;

    private readonly Subscriber _subscriber = new("Shopper@Example.com", "billing@example.com");
    private readonly IBillingGateway _gateway = Substitute.For<IBillingGateway>();
    private readonly SubscriptionService _service;

    public Subscribe()
    {
        _service = new SubscriptionService(_gateway, Substitute.For<IAppLogger<SubscriptionService>>());
        _gateway.ListPlansAsync(default).ReturnsForAnyArgs(new[]
        {
            new SubscriptionPlan { Handle = "pro", Name = "Pro", Price = 299 },
            new SubscriptionPlan { Handle = "card", Name = "Card", Price = 10, RequiresPaymentMethod = true }
        });
        _gateway.FindCustomerIdAsync(CUSTOMER_REFERENCE, Arg.Any<CancellationToken>()).Returns(CUSTOMER_ID);
        SetSubscriptions();
        _gateway.CreateSubscriptionAsync(default!, default, default!, default)
            .ReturnsForAnyArgs(c => Subscription(1, "active", "pro", c.ArgAt<string>(0)));
    }

    [Fact]
    public async Task CreatesCustomerAndSubscriptionForNewSubscriber()
    {
        _gateway.FindCustomerIdAsync(CUSTOMER_REFERENCE, Arg.Any<CancellationToken>()).Returns((long?)null);
        _gateway.CreateCustomerAsync(CUSTOMER_REFERENCE, _subscriber, Arg.Any<CancellationToken>()).Returns(CUSTOMER_ID);

        var result = await _service.SubscribeAsync(_subscriber, "PRO");

        Assert.True(result.Created);
        await _gateway.Received(1).CreateSubscriptionAsync("eshoponweb:42:pro:1", CUSTOMER_ID, "pro", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UsesCustomerCreatedByConcurrentRequest()
    {
        _gateway.FindCustomerIdAsync(CUSTOMER_REFERENCE, Arg.Any<CancellationToken>()).Returns((long?)null, CUSTOMER_ID);
        _gateway.CreateCustomerAsync(default!, default!, default).ThrowsAsyncForAnyArgs(ReferenceTaken());

        var result = await _service.SubscribeAsync(_subscriber, "pro");

        Assert.True(result.Created);
    }

    [Theory]
    [InlineData("active")]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    public async Task ReturnsExistingSubscriptionThatHasNotEnded(string state)
    {
        SetSubscriptions(Subscription(7, state, "pro"));

        var result = await _service.SubscribeAsync(_subscriber, "pro");

        Assert.False(result.Created);
        Assert.Equal(7, result.Subscription.Id);
        await _gateway.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default!, default, default!, default);
    }

    [Fact]
    public async Task ReturnsSubscriptionCreatedByConcurrentRequest()
    {
        _gateway.ListSubscriptionsAsync(CUSTOMER_ID, Arg.Any<CancellationToken>()).Returns(
            Array.Empty<CustomerSubscription>(),
            new[] { Subscription(8, "active", "pro", "eshoponweb:42:pro:1") });
        _gateway.CreateSubscriptionAsync(default!, default, default!, default).ThrowsAsyncForAnyArgs(ReferenceTaken());

        var result = await _service.SubscribeAsync(_subscriber, "pro");

        Assert.False(result.Created);
        Assert.Equal(8, result.Subscription.Id);
    }

    [Fact]
    public async Task WaitsForSubscriptionBeingCreatedByConcurrentRequest()
    {
        _gateway.ListSubscriptionsAsync(CUSTOMER_ID, Arg.Any<CancellationToken>()).Returns(
            new[] { Subscription(8, "pending", "pro") },
            new[] { Subscription(8, "active", "pro") });

        var result = await _service.SubscribeAsync(_subscriber, "pro");

        Assert.False(result.Created);
        Assert.Equal("active", result.Subscription.State);
        await _gateway.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default!, default, default!, default);
    }

    [Fact]
    public async Task UsesNewReferenceWhenPreviousSubscriptionHasEnded()
    {
        SetSubscriptions(
            Subscription(1, "canceled", "pro", "eshoponweb:42:pro:1"),
            Subscription(2, "active", "basic", "eshoponweb:42:basic:1"));

        var result = await _service.SubscribeAsync(_subscriber, "pro");

        Assert.True(result.Created);
        await _gateway.Received(1).CreateSubscriptionAsync("eshoponweb:42:pro:2", CUSTOMER_ID, "pro", Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("unknown", BillingError.PlanNotFound)]
    [InlineData("card", BillingError.PaymentMethodRequired)]
    public async Task RejectsUnavailablePlanWithoutCreatingAnything(string planHandle, BillingError expected)
    {
        var exception = await Assert.ThrowsAsync<BillingException>(() => _service.SubscribeAsync(_subscriber, planHandle));

        Assert.Equal(expected, exception.Error);
        await _gateway.DidNotReceiveWithAnyArgs().CreateCustomerAsync(default!, default!, default);
        await _gateway.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default!, default, default!, default);
    }

    [Fact]
    public async Task ListsNothingForShopperWithoutCustomer()
    {
        _gateway.FindCustomerIdAsync(CUSTOMER_REFERENCE, Arg.Any<CancellationToken>()).Returns((long?)null);

        Assert.Empty(await _service.ListSubscriptionsAsync(_subscriber));
        await _gateway.DidNotReceiveWithAnyArgs().CreateCustomerAsync(default!, default!, default);
    }

    [Theory]
    [InlineData("active", false, true)]
    [InlineData("active", true, false)]
    [InlineData("canceled", false, false)]
    public void NextBillingDateIsOnlySetWhenSubscriptionRenews(string state, bool cancelAtEndOfPeriod, bool expected)
    {
        var subscription = Subscription(1, state, "pro") with
        {
            NextAssessmentAt = DateTimeOffset.UtcNow,
            CancelAtEndOfPeriod = cancelAtEndOfPeriod
        };

        Assert.Equal(expected, subscription.NextBillingDate is not null);
    }

    private void SetSubscriptions(params CustomerSubscription[] subscriptions)
        => _gateway.ListSubscriptionsAsync(CUSTOMER_ID, Arg.Any<CancellationToken>()).Returns(subscriptions);

    private static CustomerSubscription Subscription(long id, string state, string planHandle, string? reference = null)
        => new() { Id = id, State = state, PlanHandle = planHandle, Reference = reference };

    private static BillingException ReferenceTaken() => new(BillingError.ReferenceTaken, "taken");
}

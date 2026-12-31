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
    private static readonly SubscriptionPlan _plan = new() { Handle = "gold", Name = "Gold", PriceInCents = 1000 };

    private readonly Subscriber _subscriber = new("shopper@example.com", "shopper@example.com");
    private readonly BillingCustomer _customer;
    private readonly IBillingGateway _gateway = Substitute.For<IBillingGateway>();
    private readonly SubscriptionService _service;

    private string FirstReference => $"{_subscriber.BillingReference}:gold";

    public Subscribe()
    {
        _customer = new BillingCustomer(7, _subscriber.BillingReference);
        _gateway.ListPlansAsync().ReturnsForAnyArgs(new[] { _plan });
        _gateway.FindCustomerAsync(_subscriber.BillingReference).Returns(_customer);
        _gateway.ListSubscriptionsAsync(_customer.Id).Returns(Array.Empty<CustomerSubscription>());
        _service = new SubscriptionService(_gateway, new KeyedLock(), Substitute.For<IAppLogger<SubscriptionService>>());
    }

    private static CustomerSubscription Subscription(long id, string state, string planHandle = "gold") =>
        new() { Id = id, State = state, PlanHandle = planHandle };

    private Task AssertNothingCreated() => _gateway.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default, default!, default!);

    [Fact]
    public async Task CreatesCustomerAndSubscriptionForNewShopper()
    {
        _gateway.FindCustomerAsync(_subscriber.BillingReference).Returns((BillingCustomer?)null);
        _gateway.CreateCustomerAsync(_subscriber).Returns(_customer);
        _gateway.CreateSubscriptionAsync(_customer.Id, "gold", FirstReference).Returns(Subscription(1, "active"));

        var result = await _service.SubscribeAsync(_subscriber, " GOLD ");

        Assert.True(result.Created);
        Assert.Equal(1, result.Subscription.Id);
    }

    [Theory]
    [InlineData("active")]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    [InlineData("some_future_state")]
    public async Task ReturnsExistingSubscriptionThatHasNotEnded(string state)
    {
        _gateway.ListSubscriptionsAsync(_customer.Id).Returns(new[] { Subscription(5, state) });

        var result = await _service.SubscribeAsync(_subscriber, "gold");

        Assert.False(result.Created);
        Assert.Equal(5, result.Subscription.Id);
        await AssertNothingCreated();
    }

    [Fact]
    public async Task UsesNewReferenceAfterPreviousSubscriptionEnded()
    {
        _gateway.ListSubscriptionsAsync(_customer.Id).Returns(new[]
        {
            Subscription(9, "expired"), Subscription(5, "canceled"), Subscription(12, "active", "silver")
        });
        _gateway.CreateSubscriptionAsync(_customer.Id, "gold", $"{FirstReference}:after-9").Returns(Subscription(13, "active"));

        var result = await _service.SubscribeAsync(_subscriber, "gold");

        Assert.True(result.Created);
        Assert.Equal(13, result.Subscription.Id);
    }

    [Fact]
    public async Task AdoptsSubscriptionAnotherInstanceCreatedFirst()
    {
        _gateway.CreateSubscriptionAsync(_customer.Id, "gold", FirstReference)
            .ThrowsAsync(new BillingRequestRejectedException("taken", isReferenceTaken: true));
        // Not readable at first: the other instance's request is still being processed.
        _gateway.FindSubscriptionAsync(FirstReference).Returns(null, Subscription(3, "active"));

        var result = await _service.SubscribeAsync(_subscriber, "gold");

        Assert.False(result.Created);
        Assert.Equal(3, result.Subscription.Id);
    }

    [Fact]
    public async Task AdoptsCustomerAnotherInstanceCreatedFirst()
    {
        _gateway.FindCustomerAsync(_subscriber.BillingReference).Returns(null, _customer);
        _gateway.CreateCustomerAsync(_subscriber).ThrowsAsync(new BillingRequestRejectedException("taken", isReferenceTaken: true));
        _gateway.CreateSubscriptionAsync(_customer.Id, "gold", FirstReference).Returns(Subscription(1, "active"));

        Assert.True((await _service.SubscribeAsync(_subscriber, "gold")).Created);
    }

    [Fact]
    public async Task MovesOnWhenTakenReferenceBelongsToEndedSubscription()
    {
        _gateway.CreateSubscriptionAsync(_customer.Id, "gold", FirstReference)
            .ThrowsAsync(new BillingRequestRejectedException("taken", isReferenceTaken: true));
        _gateway.FindSubscriptionAsync(FirstReference).Returns(Subscription(3, "canceled"));
        _gateway.CreateSubscriptionAsync(_customer.Id, "gold", $"{FirstReference}:after-3").Returns(Subscription(4, "active"));

        var result = await _service.SubscribeAsync(_subscriber, "gold");

        Assert.True(result.Created);
        Assert.Equal(4, result.Subscription.Id);
    }

    [Fact]
    public async Task FindsSubscriptionWhoseCreateResponseWasLost()
    {
        _gateway.CreateSubscriptionAsync(_customer.Id, "gold", FirstReference).ThrowsAsync(new BillingUnavailableException());
        _gateway.FindSubscriptionAsync(FirstReference).Returns(Subscription(3, "active"));

        var result = await _service.SubscribeAsync(_subscriber, "gold");

        Assert.True(result.Created);
        Assert.Equal(3, result.Subscription.Id);
    }

    [Fact]
    public async Task ReportsRejectionWithoutLookingForSubscription()
    {
        _gateway.CreateSubscriptionAsync(_customer.Id, "gold", FirstReference).ThrowsAsync(new BillingRequestRejectedException("no"));

        await Assert.ThrowsAsync<BillingRequestRejectedException>(() => _service.SubscribeAsync(_subscriber, "gold"));
        await _gateway.DidNotReceiveWithAnyArgs().FindSubscriptionAsync(default!);
    }

    [Fact]
    public async Task RefusesUnknownPlanWithoutCreatingCustomer()
    {
        _gateway.FindCustomerAsync(_subscriber.BillingReference).Returns((BillingCustomer?)null);

        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() => _service.SubscribeAsync(_subscriber, "platinum"));
        await _gateway.DidNotReceiveWithAnyArgs().CreateCustomerAsync(default!);
    }

    [Fact]
    public async Task RefusesPlanThatRequiresPaymentMethodWithoutCreatingCustomer()
    {
        _gateway.FindCustomerAsync(_subscriber.BillingReference).Returns((BillingCustomer?)null);
        _gateway.ListPlansAsync().ReturnsForAnyArgs(new[] { _plan with { RequiresPaymentMethod = true } });

        await Assert.ThrowsAsync<BillingRequestRejectedException>(() => _service.SubscribeAsync(_subscriber, "gold"));
        await _gateway.DidNotReceiveWithAnyArgs().CreateCustomerAsync(default!);
        await AssertNothingCreated();
    }
}

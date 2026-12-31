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
    private const string CustomerReference = "eshop:shopper@example.com";

    private static readonly SubscriptionPlan _pro = new("pro", "Pro", null, 29900, "USD", 1, "month", false);

    private readonly IBillingGateway _billing = Substitute.For<IBillingGateway>();
    private readonly ISubscriberDirectory _subscribers = Substitute.For<ISubscriberDirectory>();
    private readonly IAppLogger<SubscriptionService> _logger = Substitute.For<IAppLogger<SubscriptionService>>();
    private readonly SubscriptionService _service;

    public Subscribe()
    {
        _subscribers.FindByUserNameAsync(UserName).Returns(new Subscriber(UserName, UserName));
        _billing.ListPlansAsync(default).ReturnsForAnyArgs(new[] { _pro });
        _billing.ListSubscriptionsAsync(default, default).ReturnsForAnyArgs(Array.Empty<CustomerSubscription>());
        _billing.FindCustomerAsync(default!, default).ReturnsForAnyArgs(new BillingCustomer(7, CustomerReference));
        _billing.CreateSubscriptionAsync(default!, default).ReturnsForAnyArgs(call => Subscription(100, "active",
            // Null while a test re-stubs this call.
            call.Arg<NewSubscription>()?.Reference ?? string.Empty));
        _service = new SubscriptionService(_billing, _subscribers, new KeyedLock(), _logger);
    }

    private static CustomerSubscription Subscription(long id, string state, string reference) => new()
    {
        Id = id,
        CustomerId = 7,
        State = state,
        PlanHandle = "pro",
        Reference = reference
    };

    [Fact]
    public async Task CreatesTheCustomerThenTheSubscriptionForANewUser()
    {
        _billing.FindCustomerAsync(default!, default).ReturnsForAnyArgs((BillingCustomer?)null);
        _billing.CreateCustomerAsync(default!, default).ReturnsForAnyArgs(new BillingCustomer(7, CustomerReference));

        var result = await _service.SubscribeAsync(UserName, "PRO");

        Assert.True(result.Created);
        await _billing.Received(1).CreateCustomerAsync(
            Arg.Is<NewBillingCustomer>(c => c.Reference == CustomerReference && c.Email == UserName),
            Arg.Any<CancellationToken>());
        await _billing.Received(1).CreateSubscriptionAsync(
            new NewSubscription(7, "pro", CustomerReference + ":pro:1"), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("active")]
    [InlineData("trialing")]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    public async Task ReturnsTheExistingSubscriptionInsteadOfCreatingAnother(string state)
    {
        _billing.ListSubscriptionsAsync(default, default)
            .ReturnsForAnyArgs(new[] { Subscription(5, state, CustomerReference + ":pro:1") });

        var result = await _service.SubscribeAsync(UserName, "pro");

        Assert.False(result.Created);
        Assert.Equal(5, result.Subscription.Id);
        await _billing.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default!, default);
    }

    [Theory]
    [InlineData("canceled")]
    [InlineData("expired")]
    public async Task UsesTheNextReferenceWhenResubscribingAfterTheEnd(string state)
    {
        _billing.ListSubscriptionsAsync(default, default)
            .ReturnsForAnyArgs(new[] { Subscription(5, state, CustomerReference + ":pro:3") });

        var result = await _service.SubscribeAsync(UserName, "pro");

        Assert.True(result.Created);
        Assert.Equal(CustomerReference + ":pro:4", result.Subscription.Reference);
    }

    [Fact]
    public async Task ReadsBackTheWinnerWhenTheCreateIsRefusedAsADuplicate()
    {
        _billing.CreateSubscriptionAsync(default!, default)
            .ThrowsAsyncForAnyArgs(new BillingRejectedException("Reference: must be unique"));
        _billing.FindSubscriptionAsync(CustomerReference + ":pro:1", Arg.Any<CancellationToken>())
            .Returns(Subscription(9, "active", CustomerReference + ":pro:1"));

        var result = await _service.SubscribeAsync(UserName, "pro");

        Assert.False(result.Created);
        Assert.Equal(9, result.Subscription.Id);
    }

    [Fact]
    public async Task SurfacesTheOriginalFailureWhenNothingWasCreated()
    {
        _billing.CreateSubscriptionAsync(default!, default)
            .ThrowsAsyncForAnyArgs(new BillingUnavailableException("timed out"));
        _billing.FindSubscriptionAsync(default!, default)
            .ThrowsAsyncForAnyArgs(new BillingUnavailableException("still down"));

        var ex = await Assert.ThrowsAsync<BillingUnavailableException>(() => _service.SubscribeAsync(UserName, "pro"));

        Assert.Equal("timed out", ex.Message);
    }

    [Fact]
    public async Task ReadsBackTheCustomerWhenAnotherRequestCreatedItFirst()
    {
        _billing.FindCustomerAsync(default!, default)
            .ReturnsForAnyArgs((BillingCustomer?)null, new BillingCustomer(7, CustomerReference));
        _billing.CreateCustomerAsync(default!, default)
            .ThrowsAsyncForAnyArgs(new BillingRejectedException("Reference: must be unique"));

        var result = await _service.SubscribeAsync(UserName, "pro");

        Assert.True(result.Created);
    }

    [Fact]
    public async Task RefusesPlansOutsideTheCatalogWithoutTouchingTheCustomer()
    {
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() => _service.SubscribeAsync(UserName, "other"));

        await _billing.DidNotReceiveWithAnyArgs().FindCustomerAsync(default!, default);
    }

    [Fact]
    public async Task RefusesPlansThatNeedAPaymentMethod()
    {
        _billing.ListPlansAsync(default).ReturnsForAnyArgs(new[] { _pro with { RequiresPaymentMethod = true } });

        await Assert.ThrowsAsync<BillingRejectedException>(() => _service.SubscribeAsync(UserName, "pro"));

        await _billing.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default!, default);
    }

    [Fact]
    public async Task RefusesUnknownUsers()
    {
        await Assert.ThrowsAsync<UnknownSubscriberException>(() => _service.SubscribeAsync("ghost@example.com", "pro"));
    }

    [Fact]
    public async Task ListingDoesNotCreateACustomer()
    {
        _billing.FindCustomerAsync(default!, default).ReturnsForAnyArgs((BillingCustomer?)null);

        Assert.Empty(await _service.ListSubscriptionsAsync(UserName));

        await _billing.DidNotReceiveWithAnyArgs().CreateCustomerAsync(default!, default);
    }
}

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
    private const string CustomerReference = "eshoponweb:shopper@example.com";

    private static readonly SubscriberIdentity Shopper = new("Shopper@Example.com", "shopper@example.com");
    private static readonly SubscriptionPlan Plan = new("pro", "Pro", null, 29900, "USD", 1, "month", false);
    private static readonly BillingCustomer Customer = new(7, CustomerReference);

    private readonly IBillingGateway _billing = Substitute.For<IBillingGateway>();
    private readonly SubscriptionService _service;

    public Subscribe()
    {
        _service = new SubscriptionService(_billing, new SubscriberLock(), Substitute.For<IAppLogger<SubscriptionService>>());
        _billing.ListPlansAsync(default).ReturnsForAnyArgs(new[] { Plan });
        _billing.FindCustomerAsync(default!, default).ReturnsForAnyArgs(Customer);
        _billing.ListSubscriptionsAsync(default, default).ReturnsForAnyArgs(Array.Empty<CustomerSubscription>());
    }

    [Fact]
    public async Task CreatesCustomerAndSubscriptionForNewShopper()
    {
        _billing.FindCustomerAsync(default!, default).ReturnsForAnyArgs((BillingCustomer?)null);
        _billing.CreateCustomerAsync(default!, default).ReturnsForAnyArgs(Customer);
        _billing.CreateSubscriptionAsync(default, default!, default!, default).ReturnsForAnyArgs(Held(1));

        var result = await _service.SubscribeAsync(Shopper, "PRO");

        Assert.False(result.AlreadySubscribed);
        await _billing.Received(1).CreateCustomerAsync(
            Arg.Is<NewBillingCustomer>(c => c.Reference == CustomerReference && c.Email == "shopper@example.com"),
            Arg.Any<CancellationToken>());
        await _billing.Received(1).CreateSubscriptionAsync(7, Plan, $"{CustomerReference}:pro:1", Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("active")]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    [InlineData("a_state_added_later")]
    public async Task ReturnsExistingSubscriptionInsteadOfBuyingAgain(string state)
    {
        _billing.ListSubscriptionsAsync(default, default).ReturnsForAnyArgs(new[] { Held(1, state) });

        var result = await _service.SubscribeAsync(Shopper, "pro");

        Assert.True(result.AlreadySubscribed);
        await _billing.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default, default!, default!, default);
    }

    [Theory]
    [InlineData("canceled")]
    [InlineData("expired")]
    public async Task AllowsSigningUpAgainAfterSubscriptionEnded(string state)
    {
        _billing.ListSubscriptionsAsync(default, default).ReturnsForAnyArgs(new[] { Held(1, state) });
        _billing.CreateSubscriptionAsync(default, default!, default!, default).ReturnsForAnyArgs(Held(2));

        var result = await _service.SubscribeAsync(Shopper, "pro");

        Assert.False(result.AlreadySubscribed);
        await _billing.Received(1).CreateSubscriptionAsync(7, Plan, $"{CustomerReference}:pro:2", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReturnsTheWinnerWhenAnotherProcessTookTheReference()
    {
        _billing.CreateSubscriptionAsync(default, default!, default!, default)
            .ThrowsAsyncForAnyArgs(new BillingRejectedException(new[] { "Reference: must be unique" }));
        _billing.FindSubscriptionAsync(default!, default).ReturnsForAnyArgs(Held(9));

        var result = await _service.SubscribeAsync(Shopper, "pro");

        Assert.True(result.AlreadySubscribed);
        Assert.Equal(9, result.Subscription.Id);
    }

    [Fact]
    public async Task MovesToNextReferenceWhenItBelongsToAnEndedSubscription()
    {
        _billing.CreateSubscriptionAsync(default, default!, $"{CustomerReference}:pro:1", default)
            .ThrowsAsyncForAnyArgs(new BillingRejectedException(new[] { "Reference: must be unique" }));
        _billing.CreateSubscriptionAsync(7, Plan, $"{CustomerReference}:pro:2", Arg.Any<CancellationToken>())
            .Returns(Held(2));
        _billing.FindSubscriptionAsync(default!, default).ReturnsForAnyArgs(Held(1, "canceled"));

        var result = await _service.SubscribeAsync(Shopper, "pro");

        Assert.Equal(2, result.Subscription.Id);
    }

    [Fact]
    public async Task SurfacesGenuineRefusals()
    {
        _billing.CreateSubscriptionAsync(default, default!, default!, default)
            .ThrowsAsyncForAnyArgs(new BillingRejectedException(new[] { "Payment profile: cannot be blank." }));

        await Assert.ThrowsAsync<BillingRejectedException>(() => _service.SubscribeAsync(Shopper, "pro"));
    }

    [Fact]
    public async Task RecoversWhenTheCreateResponseIsLost()
    {
        _billing.ListSubscriptionsAsync(default, default).ReturnsForAnyArgs(
            _ => Task.FromResult<IReadOnlyList<CustomerSubscription>>(Array.Empty<CustomerSubscription>()),
            _ => Task.FromResult<IReadOnlyList<CustomerSubscription>>(new[] { Held(3) }));
        _billing.CreateSubscriptionAsync(default, default!, default!, default)
            .ThrowsAsyncForAnyArgs(new BillingUnavailableException("timed out"));

        var result = await _service.SubscribeAsync(Shopper, "pro");

        Assert.Equal(3, result.Subscription.Id);
        await _billing.ReceivedWithAnyArgs(1).CreateSubscriptionAsync(default, default!, default!, default);
    }

    [Fact]
    public async Task ConcurrentRequestsCreateOneSubscription()
    {
        var held = new List<CustomerSubscription>();
        _billing.ListSubscriptionsAsync(default, default)
            .ReturnsForAnyArgs(_ => Task.FromResult<IReadOnlyList<CustomerSubscription>>(held.ToList()));
        _billing.CreateSubscriptionAsync(default, default!, default!, default).ReturnsForAnyArgs(async _ =>
        {
            await Task.Delay(20);
            held.Add(Held(1));
            return held[0];
        });

        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => _service.SubscribeAsync(Shopper, "pro")));

        Assert.Single(results, r => !r.AlreadySubscribed);
        await _billing.ReceivedWithAnyArgs(1).CreateSubscriptionAsync(default, default!, default!, default);
    }

    [Fact]
    public async Task RejectsPlansOutsideTheCatalogWithoutTouchingTheCustomer()
    {
        await Assert.ThrowsAsync<PlanNotFoundException>(() => _service.SubscribeAsync(Shopper, "other"));

        await _billing.DidNotReceiveWithAnyArgs().FindCustomerAsync(default!, default);
    }

    private static CustomerSubscription Held(long id, string state = "active") =>
        new() { Id = id, CustomerId = 7, State = state, PlanHandle = "pro" };
}

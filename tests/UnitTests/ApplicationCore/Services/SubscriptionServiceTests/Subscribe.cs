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
    private const string Plan = "pro";
    private const string FirstReference = "eshoponweb:buyer@example.com:pro:0";

    private readonly Shopper _shopper = Shopper.ForUser("Buyer@Example.com", "buyer@example.com");
    private readonly BillingCustomer _customer = new(7, "eshoponweb:buyer@example.com");
    private readonly IBillingGateway _billing = Substitute.For<IBillingGateway>();
    private readonly SubscriptionService _service;

    public Subscribe()
    {
        _billing.ListPlansAsync(default).ReturnsForAnyArgs(new[] { new SubscriptionPlan(Plan, "Pro", null, 100, 1, "month", false) });
        _billing.FindCustomerAsync(_customer.Reference, default).ReturnsForAnyArgs(_customer);
        _billing.ListSubscriptionsAsync(_customer.Id, default).ReturnsForAnyArgs(Array.Empty<ShopperSubscription>());
        _billing.CreateSubscriptionAsync(default!, default)
            // Null-conditional: re-stubbing this method in a test invokes this stub with a null argument.
            .ReturnsForAnyArgs(call => Subscription(1, "active", call.Arg<NewSubscription>()?.Reference ?? string.Empty));
        _service = new SubscriptionService(_billing, new KeyedAsyncLock(), Substitute.For<IAppLogger<SubscriptionService>>());
    }

    private ShopperSubscription Subscription(int id, string state, string reference) =>
        new(id, reference, _customer.Id, Plan, "Pro", 100, "USD", 1, "month", state, null, null, false, "remittance");

    [Fact]
    public async Task CreatesCustomerWhenShopperHasNone()
    {
        _billing.FindCustomerAsync(default!, default).ReturnsForAnyArgs((BillingCustomer?)null);
        _billing.CreateCustomerAsync(default!, default).ReturnsForAnyArgs(_customer);

        var result = await _service.SubscribeAsync(_shopper, Plan);

        Assert.True(result.Created);
        Assert.Equal("eshoponweb:buyer@example.com", _shopper.Reference);
        await _billing.Received(1).CreateCustomerAsync(_shopper, Arg.Any<CancellationToken>());
        await _billing.Received(1).CreateSubscriptionAsync(
            new NewSubscription(_customer.Id, Plan, FirstReference), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("active")]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    [InlineData("a_state_added_later")]
    public async Task ReturnsExistingSubscriptionThatHasNotEnded(string state)
    {
        _billing.ListSubscriptionsAsync(_customer.Id, default).ReturnsForAnyArgs(new[] { Subscription(5, state, FirstReference) });

        var result = await _service.SubscribeAsync(_shopper, Plan);

        Assert.False(result.Created);
        Assert.Equal(5, result.Subscription.Id);
        await _billing.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default!, default);
    }

    [Fact]
    public async Task SubscribesAgainWithANewReferenceAfterCancellation()
    {
        _billing.ListSubscriptionsAsync(_customer.Id, default).ReturnsForAnyArgs(new[] { Subscription(5, "canceled", FirstReference) });

        var result = await _service.SubscribeAsync(_shopper, Plan);

        Assert.True(result.Created);
        Assert.EndsWith(":pro:1", result.Subscription.Reference);
    }

    [Fact]
    public async Task ConcurrentRequestsCreateOneSubscription()
    {
        var created = new List<ShopperSubscription>();
        _billing.ListSubscriptionsAsync(_customer.Id, default).ReturnsForAnyArgs(_ => created.ToArray());
        _billing.CreateSubscriptionAsync(default!, default).ReturnsForAnyArgs(async call =>
        {
            await Task.Delay(50);
            var subscription = Subscription(created.Count + 1, "active", call.Arg<NewSubscription>().Reference);
            created.Add(subscription);
            return subscription;
        });

        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => _service.SubscribeAsync(_shopper, Plan)));

        Assert.Single(created);
        Assert.Single(results, r => r.Created);
    }

    [Fact]
    public async Task ReturnsTheWinnerWhenAnotherInstanceTookTheReference()
    {
        _billing.CreateSubscriptionAsync(default!, default).ThrowsAsyncForAnyArgs(Rejected());
        _billing.FindSubscriptionAsync(FirstReference, default).ReturnsForAnyArgs(Subscription(9, "active", FirstReference));

        var result = await _service.SubscribeAsync(_shopper, Plan);

        Assert.False(result.Created);
        Assert.Equal(9, result.Subscription.Id);
    }

    [Fact]
    public async Task ReportsARejectionThatIsNotAboutTheReference()
    {
        _billing.CreateSubscriptionAsync(default!, default).ThrowsAsyncForAnyArgs(Rejected());
        _billing.FindSubscriptionAsync(default!, default).ReturnsForAnyArgs((ShopperSubscription?)null);

        await Assert.ThrowsAsync<BillingException>(() => _service.SubscribeAsync(_shopper, Plan));

        await _billing.ReceivedWithAnyArgs(1).CreateSubscriptionAsync(default!, default);
    }

    [Fact]
    public async Task RejectsAPlanOutsideTheCatalogWithoutTouchingCustomers()
    {
        await Assert.ThrowsAsync<PlanNotFoundException>(() => _service.SubscribeAsync(_shopper, "other"));

        await _billing.DidNotReceiveWithAnyArgs().FindCustomerAsync(default!, default);
        await _billing.DidNotReceiveWithAnyArgs().CreateCustomerAsync(default!, default);
    }

    private static BillingException Rejected() => new(BillingFailure.Rejected, "rejected");
}

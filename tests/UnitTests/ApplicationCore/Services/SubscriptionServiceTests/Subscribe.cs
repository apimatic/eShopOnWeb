using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.UnitTests.Builders;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class Subscribe
{
    private readonly FakeBillingGateway _billing = new();
    private readonly Subscriber _shopper = Subscriber.FromAccount("shopper@example.com", "shopper@example.com");
    private readonly SubscriptionService _service;

    public Subscribe()
    {
        _service = new SubscriptionService(_billing, Substitute.For<IAppLogger<SubscriptionService>>());
    }

    [Fact]
    public async Task CreatesCustomerAndSubscription()
    {
        var result = await _service.SubscribeAsync(_shopper, "pro");

        Assert.True(result.Created);
        Assert.Equal("pro", result.Subscription.PlanHandle);
        Assert.Equal("eshoponweb:shopper@example.com:pro:1", result.Subscription.Reference);
        Assert.Equal(_shopper.CustomerReference, Assert.Single(_billing.Customers).Customer.Reference);
    }

    [Fact]
    public async Task ReturnsExistingSubscriptionWhenRepeated()
    {
        var first = await _service.SubscribeAsync(_shopper, "pro");
        var second = await _service.SubscribeAsync(_shopper, "pro");

        Assert.False(second.Created);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task CreatesOnceWhenCalledConcurrently()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 20)
            .Select(_ => Task.Run(() => _service.SubscribeAsync(_shopper, "pro"))));

        Assert.Single(results, r => r.Created);
        Assert.Single(_billing.Customers);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task KeepsPlansIndependent()
    {
        await _service.SubscribeAsync(_shopper, "pro");
        var basic = await _service.SubscribeAsync(_shopper, "basic");

        Assert.True(basic.Created);
        Assert.Single(_billing.Customers);
        Assert.Equal(2, _billing.Subscriptions.Count);
    }

    [Theory]
    [InlineData("canceled")]
    [InlineData("expired")]
    [InlineData("failed_to_create")]
    [InlineData("trial_ended")]
    public async Task AllowsSubscribingAgainAfterTheSubscriptionEnds(string endedState)
    {
        var first = await _service.SubscribeAsync(_shopper, "pro");
        _billing.SetState(first.Subscription.Id, endedState);

        var again = await _service.SubscribeAsync(_shopper, "pro");

        Assert.True(again.Created);
        Assert.Equal("eshoponweb:shopper@example.com:pro:2", again.Subscription.Reference);
    }

    [Theory]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    [InlineData("unpaid")]
    [InlineData("a_state_added_later")]
    public async Task DoesNotDoubleBillWhileTheSubscriptionHasNotEnded(string state)
    {
        var first = await _service.SubscribeAsync(_shopper, "pro");
        _billing.SetState(first.Subscription.Id, state);

        var again = await _service.SubscribeAsync(_shopper, "pro");

        Assert.False(again.Created);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task ReturnsTheWinnersSubscriptionWhenAnotherProcessCreatesItFirst()
    {
        _billing.BeforeCreateSubscription = (customerId, plan, reference) => _billing.Add(customerId, plan, reference);

        var result = await _service.SubscribeAsync(_shopper, "pro");

        Assert.False(result.Created);
        Assert.Equal(Assert.Single(_billing.Subscriptions).Id, result.Subscription.Id);
    }

    [Fact]
    public async Task WaitsForAWinnerThatIsStillPending()
    {
        long id = 0;
        _billing.BeforeCreateSubscription = (customerId, plan, reference) =>
        {
            id = _billing.Add(customerId, plan, reference, "pending").Id;
            _ = Task.Delay(200).ContinueWith(_ => _billing.SetState(id, "active"));
        };

        var result = await _service.SubscribeAsync(_shopper, "pro");

        Assert.Equal("active", result.Subscription.State);
        Assert.NotNull(result.Subscription.NextBillingDate);
    }

    [Fact]
    public async Task SkipsAReferenceHeldByAnEndedSubscriptionThatIsNotListed()
    {
        // Held by a subscription since moved to another customer, so the shopper's list omits it.
        _billing.Add(customerId: 999, "pro", "eshoponweb:shopper@example.com:pro:1", "canceled");

        var result = await _service.SubscribeAsync(_shopper, "pro");

        Assert.True(result.Created);
        Assert.Equal("eshoponweb:shopper@example.com:pro:2", result.Subscription.Reference);
    }

    [Fact]
    public async Task RecoversWhenTheCreateResponseIsLost()
    {
        _billing.LoseNextCreateResponse = true;

        var result = await _service.SubscribeAsync(_shopper, "pro");

        Assert.True(result.Created);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task ReportsAnOutageWhenNothingWasCreated()
    {
        _billing.BeforeCreateSubscription = (_, _, _) => throw new BillingUnavailableException();

        await Assert.ThrowsAsync<BillingUnavailableException>(() => _service.SubscribeAsync(_shopper, "pro"));

        Assert.Empty(_billing.Subscriptions);
    }

    [Fact]
    public async Task RejectsAnUnknownPlanWithoutCreatingAnything()
    {
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() => _service.SubscribeAsync(_shopper, "nope"));

        Assert.Empty(_billing.Customers);
    }

    [Fact]
    public async Task RejectsAPlanThatRequiresAPaymentMethodWithoutCreatingAnything()
    {
        await Assert.ThrowsAsync<PaymentMethodRequiredException>(
            () => _service.SubscribeAsync(_shopper, "card-only"));

        Assert.Empty(_billing.Customers);
    }

    [Fact]
    public async Task ListingSubscriptionsNeverCreatesACustomer()
    {
        var subscriptions = await _service.ListSubscriptionsAsync(_shopper);

        Assert.Empty(subscriptions);
        Assert.Empty(_billing.Customers);
    }
}

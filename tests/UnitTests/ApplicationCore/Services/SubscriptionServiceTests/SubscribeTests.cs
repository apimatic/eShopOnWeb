using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class SubscribeTests
{
    private readonly FakeBillingGateway _billing = new();
    private readonly Subscriber _subscriber = new("Shopper@Example.com", "Shopper@Example.com");
    private readonly SubscriptionService _service;

    public SubscribeTests()
    {
        _service = new SubscriptionService(_billing, new KeyedAsyncLock(),
            Substitute.For<IAppLogger<SubscriptionService>>());
    }

    [Fact]
    public async Task CreatesCustomerAndSubscription()
    {
        var result = await _service.SubscribeAsync(_subscriber, "pro");

        Assert.True(result.Created);
        Assert.Equal("shopper@example.com", Assert.Single(_billing.Customers).Reference);
        Assert.Equal("shopper@example.com:pro", result.Subscription.Reference);
        Assert.Equal(29900, result.Subscription.PriceInCents);
    }

    [Fact]
    public async Task ReturnsExistingSubscriptionWhenRepeated()
    {
        var first = await _service.SubscribeAsync(_subscriber, "pro");
        var second = await _service.SubscribeAsync(_subscriber, "PRO");

        Assert.False(second.Created);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task ConcurrentRequestsCreateOneCustomerAndOneSubscription()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => _service.SubscribeAsync(_subscriber, "pro")));

        Assert.Single(results, r => r.Created);
        Assert.Single(_billing.Customers);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task ReturnsTheWinnerWhenAnotherProcessSubscribesFirst()
    {
        CustomerSubscription? winner = null;
        _billing.BeforeCreateSubscription = (customerId, plan, reference) =>
            winner = _billing.Add(customerId, plan, reference, "active");

        var result = await _service.SubscribeAsync(_subscriber, "pro");

        Assert.False(result.Created);
        Assert.Equal(winner!.Id, result.Subscription.Id);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task RecoversWhenTheSignupResponseIsLost()
    {
        _billing.LoseCreateResponse = true;

        var result = await _service.SubscribeAsync(_subscriber, "pro");

        Assert.True(result.Created);
        Assert.Single(_billing.Subscriptions);
    }

    [Theory]
    [InlineData("canceled")]
    [InlineData("expired")]
    public async Task CanSubscribeAgainOnceEnded(string endState)
    {
        var first = await _service.SubscribeAsync(_subscriber, "pro");
        _billing.SetState(first.Subscription.Id, endState);

        var second = await _service.SubscribeAsync(_subscriber, "pro");
        _billing.SetState(second.Subscription.Id, endState);
        var third = await _service.SubscribeAsync(_subscriber, "pro");

        Assert.True(third.Created);
        Assert.Equal("shopper@example.com:pro:2", second.Subscription.Reference);
        Assert.Equal("shopper@example.com:pro:3", third.Subscription.Reference);
    }

    [Theory]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    [InlineData("a_state_added_later")]
    public async Task DoesNotDuplicateASubscriptionThatIsStillHeld(string state)
    {
        var first = await _service.SubscribeAsync(_subscriber, "pro");
        _billing.SetState(first.Subscription.Id, state);

        var second = await _service.SubscribeAsync(_subscriber, "pro");

        Assert.False(second.Created);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task AllowsOneSubscriptionPerPlan()
    {
        await _service.SubscribeAsync(_subscriber, "pro");
        var basic = await _service.SubscribeAsync(_subscriber, "basic");

        Assert.True(basic.Created);
        Assert.Single(_billing.Customers);
        Assert.Equal(2, (await _service.ListSubscriptionsAsync(_subscriber)).Count);
    }

    [Fact]
    public async Task UnknownPlanHasNoSideEffects()
    {
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() => _service.SubscribeAsync(_subscriber, "nope"));

        Assert.Empty(_billing.Customers);
    }

    [Fact]
    public async Task RefusesPlanThatRequiresAPaymentMethod()
    {
        await Assert.ThrowsAsync<PaymentMethodRequiredException>(() => _service.SubscribeAsync(_subscriber, "card-only"));

        Assert.Empty(_billing.Customers);
    }

    [Fact]
    public async Task ListingDoesNotCreateACustomer()
    {
        Assert.Empty(await _service.ListSubscriptionsAsync(_subscriber));
        Assert.Empty(_billing.Customers);
    }
}

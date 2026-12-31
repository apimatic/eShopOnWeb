using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class Subscribe
{
    private readonly Shopper _shopper = new("Demo@Example.com", "demo@example.com");
    private readonly FakeBillingGateway _gateway = new();
    private readonly KeyedLock _locks = new();

    private SubscriptionService Service(KeyedLock? locks = null) =>
        new(_gateway, locks ?? _locks, Substitute.For<IAppLogger<SubscriptionService>>());

    [Fact]
    public async Task CreatesCustomerAndSubscriptionWithDerivedReferences()
    {
        var result = await Service().SubscribeAsync(_shopper, "pro");

        Assert.True(result.Created);
        Assert.Equal("eshop:demo@example.com", Assert.Single(_gateway.Customers).Reference);
        Assert.Equal("eshop:demo@example.com:pro:1", result.Subscription.Reference);
    }

    [Fact]
    public async Task ReturnsExistingSubscriptionWhenRepeated()
    {
        var first = await Service().SubscribeAsync(_shopper, "pro");
        var second = await Service().SubscribeAsync(_shopper, "pro");

        Assert.False(second.Created);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
        Assert.Single(_gateway.Subscriptions);
    }

    [Fact]
    public async Task CreatesOneSubscriptionForConcurrentRequests()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 20)
            .Select(_ => Service().SubscribeAsync(_shopper, "pro")));

        Assert.Single(_gateway.Customers);
        Assert.Single(_gateway.Subscriptions);
        Assert.Single(results, r => r.Created);
        Assert.Equal(0, _locks.ActiveKeys);
    }

    [Fact]
    public async Task CreatesOneSubscriptionAcrossProcesses()
    {
        // Separate locks stand in for separate hosts; only the billing system's uniqueness rule is shared.
        var results = await Task.WhenAll(Enumerable.Range(0, 5)
            .Select(_ => Service(new KeyedLock()).SubscribeAsync(_shopper, "pro")));

        Assert.Single(_gateway.Customers);
        Assert.Single(_gateway.Subscriptions);
        Assert.Single(results.Select(r => r.Subscription.Id).Distinct());
    }

    [Fact]
    public async Task AllowsOneSubscriptionPerPlan()
    {
        await Service().SubscribeAsync(_shopper, "pro");
        var basic = await Service().SubscribeAsync(_shopper, "basic");

        Assert.True(basic.Created);
        Assert.Equal(2, _gateway.Subscriptions.Count);
    }

    [Theory]
    [InlineData("canceled")]
    [InlineData("expired")]
    [InlineData("trial_ended")]
    [InlineData("failed_to_create")]
    public async Task SubscribesAgainAfterSubscriptionEnded(string endState)
    {
        var first = await Service().SubscribeAsync(_shopper, "pro");
        _gateway.SetState(first.Subscription.Id, endState);

        var second = await Service().SubscribeAsync(_shopper, "pro");

        Assert.True(second.Created);
        Assert.Equal("eshop:demo@example.com:pro:2", second.Subscription.Reference);
    }

    [Theory]
    [InlineData("past_due")]
    [InlineData("unpaid")]
    [InlineData("on_hold")]
    [InlineData("a_state_added_later")]
    public async Task DoesNotSubscribeTwiceWhileSubscriptionIsUnresolved(string state)
    {
        var first = await Service().SubscribeAsync(_shopper, "pro");
        _gateway.SetState(first.Subscription.Id, state);

        var second = await Service().SubscribeAsync(_shopper, "pro");

        Assert.False(second.Created);
        Assert.Single(_gateway.Subscriptions);
    }

    [Fact]
    public async Task RecoversWhenResponseToCreateIsLost()
    {
        _gateway.AfterCreateSubscription = new BillingUnavailableException("timed out");

        var result = await Service().SubscribeAsync(_shopper, "pro");

        Assert.False(result.Created);
        Assert.Equal(Assert.Single(_gateway.Subscriptions).Subscription.Id, result.Subscription.Id);
    }

    [Fact]
    public async Task ReportsFailureWhenNothingWasCreated()
    {
        _gateway.BeforeCreateSubscription = _ => throw new BillingRejectedException(new[] { "No." });

        await Assert.ThrowsAsync<BillingRejectedException>(() => Service().SubscribeAsync(_shopper, "pro"));
        Assert.Empty(_gateway.Subscriptions);
        Assert.Equal(0, _locks.ActiveKeys);
    }

    [Fact]
    public async Task RefusesUnknownPlanWithoutTouchingCustomers()
    {
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(
            () => Service().SubscribeAsync(_shopper, "not-on-offer"));
        Assert.Empty(_gateway.Customers);
    }

    [Fact]
    public async Task RefusesPlanThatRequiresPaymentMethod()
    {
        await Assert.ThrowsAsync<PaymentMethodRequiredException>(
            () => Service().SubscribeAsync(_shopper, "card-only"));
        Assert.Empty(_gateway.Subscriptions);
    }

    [Fact]
    public async Task ListsNothingAndCreatesNothingForShopperWithoutCustomer()
    {
        Assert.Empty(await Service().ListSubscriptionsAsync(_shopper));
        Assert.Empty(_gateway.Customers);
    }
}

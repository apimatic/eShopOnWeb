using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class Subscribe
{
    private readonly Shopper _shopper = new("shopper@example.com", "shopper@example.com");
    private readonly InMemoryBillingGateway _billing = new();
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
        Assert.Single(_billing.Customers);
        Assert.Equal(result.Subscription, Assert.Single(await _service.ListSubscriptionsAsync(_shopper.UserName)));
    }

    [Fact]
    public async Task CreatesOnlyOneSubscriptionGivenConcurrentRequests()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Task.Run(() => _service.SubscribeAsync(_shopper, "pro"))));

        Assert.Single(_billing.Customers);
        Assert.Single(_billing.Subscriptions);
        Assert.Single(results, r => r.Created);
        Assert.Single(results.Select(r => r.Subscription.Id).Distinct());
    }

    [Fact]
    public async Task TreatsUserNamesAsCaseInsensitive()
    {
        await _service.SubscribeAsync(_shopper, "pro");
        var result = await _service.SubscribeAsync(_shopper with { UserName = "Shopper@Example.com" }, "pro");

        Assert.False(result.Created);
        Assert.Single(_billing.Customers);
    }

    [Fact]
    public async Task UsesCustomerCreatedByCompetingRequest()
    {
        _billing.BeforeCreateCustomer = () => _billing.Customers[BillingReferences.ForCustomer(_shopper.UserName)] = 42;

        Assert.True((await _service.SubscribeAsync(_shopper, "pro")).Created);
        Assert.Equal(42, Assert.Single(_billing.Customers).Value);
    }

    [Fact]
    public async Task ReturnsSubscriptionCreatedByCompetingRequest()
    {
        _billing.BeforeCreateSubscription = reference => _billing.Add(reference, "pro");

        var result = await _service.SubscribeAsync(_shopper, "pro");

        Assert.False(result.Created);
        Assert.Equal(Assert.Single(_billing.Subscriptions), result.Subscription);
    }

    [Fact]
    public async Task WaitsForPendingSubscriptionToSettle()
    {
        var id = (await _service.SubscribeAsync(_shopper, "pro")).Subscription.Id;
        _billing.SetState(id, "pending");

        var second = _service.SubscribeAsync(_shopper, "pro");
        await Task.Delay(100);
        _billing.SetState(id, "active");

        Assert.Equal("active", (await second).Subscription.State);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task RecoversSubscriptionWhenResponseIsLost()
    {
        _billing.AfterCreateSubscription = () => throw new BillingUnavailableException("timeout");

        var result = await _service.SubscribeAsync(_shopper, "pro");

        Assert.True(result.Created);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task ReportsFailureWhenNothingWasCreated()
    {
        _billing.BeforeCreateSubscription = _ => throw new BillingUnavailableException("down");

        await Assert.ThrowsAsync<BillingUnavailableException>(() => _service.SubscribeAsync(_shopper, "pro"));
    }

    [Theory]
    [InlineData("canceled")]
    [InlineData("expired")]
    [InlineData("trial_ended")]
    public async Task CanSubscribeAgainAfterSubscriptionEnded(string endState)
    {
        for (var round = 1; round <= 3; round++)
        {
            var result = await _service.SubscribeAsync(_shopper, "pro");

            Assert.True(result.Created);
            Assert.Equal(round, _billing.Subscriptions.Count);
            _billing.SetState(result.Subscription.Id, endState);
        }
    }

    [Theory]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    [InlineData("some_future_state")]
    public async Task DoesNotDuplicateSubscriptionThatHasNotEnded(string state)
    {
        var first = await _service.SubscribeAsync(_shopper, "pro");
        _billing.SetState(first.Subscription.Id, state);

        Assert.False((await _service.SubscribeAsync(_shopper, "pro")).Created);
    }

    [Fact]
    public async Task CanSubscribeAgainAfterSubscriptionWasMovedToAnotherPlan()
    {
        var first = await _service.SubscribeAsync(_shopper, "pro");
        _billing.Subscriptions[0] = first.Subscription with { PlanHandle = "basic" };

        Assert.True((await _service.SubscribeAsync(_shopper, "pro")).Created);
    }

    [Fact]
    public async Task KeepsPlansAndShoppersApart()
    {
        Assert.True((await _service.SubscribeAsync(_shopper, "pro")).Created);
        Assert.True((await _service.SubscribeAsync(_shopper, "basic")).Created);

        Assert.NotEqual(BillingReferences.ForCustomer("a@example.com"), BillingReferences.ForCustomer("b@example.com"));
    }

    [Fact]
    public async Task RejectsUnknownPlanWithoutCreatingCustomer()
    {
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() => _service.SubscribeAsync(_shopper, "nope"));
        Assert.Empty(_billing.Customers);
    }

    [Fact]
    public async Task RejectsPlanThatRequiresPaymentMethodWithoutCreatingCustomer()
    {
        await Assert.ThrowsAsync<BillingRejectedException>(() => _service.SubscribeAsync(_shopper, "card-only"));
        Assert.Empty(_billing.Customers);
    }
}

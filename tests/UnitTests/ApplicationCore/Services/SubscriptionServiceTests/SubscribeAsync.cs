using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class SubscribeAsync
{
    private static readonly Subscriber Shopper = new("Shopper@Example.com", "shopper@example.com");

    private readonly FakeBillingGateway _billing = new();
    private readonly SubscriptionService _service;

    public SubscribeAsync()
    {
        _service = new SubscriptionService(_billing, new KeyedAsyncLock(),
            Substitute.For<IAppLogger<SubscriptionService>>());
    }

    [Fact]
    public async Task CreatesCustomerAndSubscriptionForNewShopper()
    {
        var result = await _service.SubscribeAsync(Shopper, "pro");

        Assert.True(result.Created);
        Assert.Equal("eshoponweb:shopper@example.com", Assert.Single(_billing.Customers).Reference);
        Assert.Equal("eshoponweb:1:pro:1", Assert.Single(_billing.Subscriptions).Reference);
    }

    [Fact]
    public async Task ReturnsExistingSubscriptionOnRepeat()
    {
        var first = await _service.SubscribeAsync(Shopper, "pro");
        var second = await _service.SubscribeAsync(Shopper, "PRO");

        Assert.False(second.Created);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task CreatesOnlyOnceUnderConcurrentRequests()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 10)
            .Select(_ => _service.SubscribeAsync(Shopper, "pro")));

        Assert.Single(results, r => r.Created);
        Assert.Single(_billing.Customers);
        Assert.Single(_billing.Subscriptions);
    }

    [Theory]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    [InlineData("unpaid")]
    [InlineData("trialing")]
    public async Task TreatsUnfinishedStatesAsStillSubscribed(string state)
    {
        _billing.Customers.Add(new BillingCustomer(1, "eshoponweb:shopper@example.com"));
        _billing.Subscriptions.Add(FakeBillingGateway.Subscription(1, state, "pro", null));

        var result = await _service.SubscribeAsync(Shopper, "pro");

        Assert.False(result.Created);
    }

    [Theory]
    [InlineData("canceled")]
    [InlineData("expired")]
    public async Task SubscribesAgainAfterSubscriptionEnded(string state)
    {
        _billing.Customers.Add(new BillingCustomer(1, "eshoponweb:shopper@example.com"));
        _billing.Subscriptions.Add(FakeBillingGateway.Subscription(1, state, "pro", "eshoponweb:1:pro:1"));

        var result = await _service.SubscribeAsync(Shopper, "pro");

        Assert.True(result.Created);
        Assert.Equal("eshoponweb:1:pro:2", result.Subscription.Reference);
    }

    [Fact]
    public async Task ReportsSubscriptionWhoseCreateResponseWasLost()
    {
        _billing.StoreBeforeFailing = true;
        _billing.FailNextCreate = new BillingUnavailableException("timeout");

        var result = await _service.SubscribeAsync(Shopper, "pro");

        Assert.True(result.Created);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task SurfacesFailureWhenNothingWasCreated()
    {
        _billing.FailNextCreate = new BillingRejectedException(new[] { "nope" });

        await Assert.ThrowsAsync<BillingRejectedException>(() => _service.SubscribeAsync(Shopper, "pro"));
        Assert.Empty(_billing.Subscriptions);
    }

    [Fact]
    public async Task RejectsPlanOutsideTheCatalogWithoutTouchingCustomers()
    {
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(
            () => _service.SubscribeAsync(Shopper, "unknown"));
        Assert.Empty(_billing.Customers);
    }

    [Fact]
    public async Task RejectsPlanThatNeedsAPaymentMethod()
    {
        await Assert.ThrowsAsync<BillingRejectedException>(() => _service.SubscribeAsync(Shopper, "card-only"));
        Assert.Empty(_billing.Customers);
        Assert.Empty(_billing.Subscriptions);
    }
}

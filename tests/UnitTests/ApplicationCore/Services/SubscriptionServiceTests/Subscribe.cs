using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class Subscribe
{
    private readonly FakeBillingGateway _billing = new();
    private readonly Subscriber _shopper = new("Shopper@Example.com", "shopper@example.com");
    private readonly SubscriptionService _service;

    public Subscribe()
    {
        _service = new SubscriptionService(_billing, new SubscriberLock());
    }

    private Task<SubscribeResult> SubscribeTo(string plan) =>
        _service.SubscribeAsync(_shopper, plan, CancellationToken.None);

    [Fact]
    public async Task CreatesTheCustomerAndTheSubscription()
    {
        var result = await SubscribeTo("pro");

        Assert.True(result.Created);
        Assert.Equal("eshoponweb:shopper@example.com", Assert.Single(_billing.Customers).Reference);
        Assert.Equal("eshoponweb:shopper@example.com:pro:1", result.Subscription.Reference);
    }

    [Fact]
    public async Task ReturnsTheExistingSubscriptionWhenRepeated()
    {
        var first = await SubscribeTo("pro");
        var second = await SubscribeTo("PRO");

        Assert.False(second.Created);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task CreatesOneSubscriptionForConcurrentRequests()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => SubscribeTo("pro")));

        Assert.Single(_billing.Customers);
        Assert.Single(_billing.Subscriptions);
        Assert.Single(results, r => r.Created);
    }

    [Theory]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    [InlineData("unpaid")]
    public async Task DoesNotDuplicateASubscriptionThatIsMerelyInTrouble(string state)
    {
        await _service.SubscribeAsync(_shopper, "basic", CancellationToken.None);
        _billing.Add(_billing.Customers[0].Id, "pro", "eshoponweb:shopper@example.com:pro:1", state);

        var result = await SubscribeTo("pro");

        Assert.False(result.Created);
        Assert.Equal(state, result.Subscription.State);
    }

    [Fact]
    public async Task AllowsSubscribingAgainAfterCancellation()
    {
        await _service.SubscribeAsync(_shopper, "basic", CancellationToken.None);
        _billing.Add(_billing.Customers[0].Id, "pro", "eshoponweb:shopper@example.com:pro:1", "canceled");

        var result = await SubscribeTo("pro");

        Assert.True(result.Created);
        Assert.Equal("eshoponweb:shopper@example.com:pro:2", result.Subscription.Reference);
    }

    [Fact]
    public async Task FindsTheSubscriptionWhenTheResponseWasLost()
    {
        _billing.FailNextCreate = new BillingUnavailableException("timeout");
        _billing.RecordBeforeFailing = true;

        var result = await SubscribeTo("pro");

        Assert.True(result.Created);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task ReturnsTheWinnerWhenAnotherInstanceGotThereFirst()
    {
        _billing.FailNextCreate = new BillingRequestRejectedException(new[] { "Reference: must be unique" });
        _billing.RecordBeforeFailing = true;

        var result = await SubscribeTo("pro");

        Assert.False(result.Created);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task ReportsTheFailureWhenNothingWasCreated()
    {
        _billing.FailNextCreate = new BillingRequestRejectedException(new[] { "No payment method" });

        await Assert.ThrowsAsync<BillingRequestRejectedException>(() => SubscribeTo("pro"));
        Assert.Empty(_billing.Subscriptions);
    }

    [Fact]
    public async Task RejectsAPlanOutsideTheCatalog()
    {
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() => SubscribeTo("nope"));
        Assert.Empty(_billing.Customers);
    }

    [Fact]
    public async Task RejectsAPlanThatRequiresACard()
    {
        await Assert.ThrowsAsync<BillingRequestRejectedException>(() => SubscribeTo("card-only"));
        Assert.Empty(_billing.Customers);
    }

    [Fact]
    public async Task ListingDoesNotCreateACustomer()
    {
        var subscriptions = await _service.ListSubscriptionsAsync(_shopper, CancellationToken.None);

        Assert.Empty(subscriptions);
        Assert.Empty(_billing.Customers);
    }
}

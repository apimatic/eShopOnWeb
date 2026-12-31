using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class Subscribe
{
    private readonly InMemoryBillingGateway _billing = new();
    private readonly Subscriber _subscriber = new("Demo.User@Example.com", "demo.user@example.com");

    private SubscriptionService NewService(KeyedAsyncLock? subscriberLock = null) =>
        new(_billing, subscriberLock ?? new KeyedAsyncLock());

    [Fact]
    public async Task CreatesCustomerAndSubscriptionForNewShopper()
    {
        var result = await NewService().SubscribeAsync(_subscriber, "pro", default);

        Assert.True(result.Created);
        Assert.Equal("demo.user@example.com:pro", result.Subscription.Reference);
        Assert.Equal("demo.user@example.com", Assert.Single(_billing.Customers).Key);
    }

    [Fact]
    public async Task ReturnsExistingSubscriptionWhenRepeated()
    {
        var service = NewService();
        var first = await service.SubscribeAsync(_subscriber, "pro", default);

        var second = await service.SubscribeAsync(_subscriber, "PRO", default);

        Assert.False(second.Created);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task CreatesOnlyOneSubscriptionForConcurrentRequests()
    {
        var subscriberLock = new KeyedAsyncLock();

        var results = await Task.WhenAll(Enumerable.Range(0, 10)
            .Select(_ => Task.Run(() => NewService(subscriberLock).SubscribeAsync(_subscriber, "pro", default))));

        Assert.Single(results, r => r.Created);
        Assert.Single(_billing.Customers);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task AdoptsCustomerCreatedByAnotherProcess()
    {
        _billing.BeforeCreateCustomer = () => _billing.Customers[_subscriber.Reference] = 500;

        var result = await NewService().SubscribeAsync(_subscriber, "pro", default);

        Assert.True(result.Created);
        Assert.Equal(500, Assert.Single(_billing.Subscriptions).CustomerId);
    }

    [Fact]
    public async Task AdoptsSubscriptionCreatedByAnotherProcess()
    {
        _billing.BeforeCreateSubscription = () => _billing.Add(1, "pro", "demo.user@example.com:pro");

        var result = await NewService().SubscribeAsync(_subscriber, "pro", default);

        Assert.False(result.Created);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task SurfacesRejectionWhenNoSubscriptionResulted()
    {
        _billing.BeforeCreateSubscription = () => throw new BillingRejectedException(new[] { "No payment method." });

        var error = await Assert.ThrowsAsync<BillingRejectedException>(
            () => NewService().SubscribeAsync(_subscriber, "pro", default));

        Assert.Equal("No payment method.", error.Message);
    }

    [Theory]
    [InlineData("canceled")]
    [InlineData("expired")]
    public async Task AllowsSigningUpAgainAfterSubscriptionEnded(string endedState)
    {
        _billing.Customers[_subscriber.Reference] = 7;
        _billing.Add(7, "pro", "demo.user@example.com:pro", endedState);

        var result = await NewService().SubscribeAsync(_subscriber, "pro", default);

        Assert.True(result.Created);
        Assert.Equal("demo.user@example.com:pro:2", result.Subscription.Reference);
    }

    [Theory]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    public async Task DoesNotDuplicateSubscriptionInProblemState(string state)
    {
        _billing.Customers[_subscriber.Reference] = 7;
        _billing.Add(7, "pro", "demo.user@example.com:pro", state);

        var result = await NewService().SubscribeAsync(_subscriber, "pro", default);

        Assert.False(result.Created);
    }

    [Fact]
    public async Task RejectsPlanOutsideTheProductFamily()
    {
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(
            () => NewService().SubscribeAsync(_subscriber, "enterprise", default));

        Assert.Empty(_billing.Customers);
    }

    [Fact]
    public async Task ListingDoesNotCreateACustomer()
    {
        var subscriptions = await NewService().ListSubscriptionsAsync(_subscriber, default);

        Assert.Empty(subscriptions);
        Assert.Empty(_billing.Customers);
    }
}

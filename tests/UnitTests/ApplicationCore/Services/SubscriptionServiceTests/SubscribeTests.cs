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
    private readonly Subscriber _subscriber = new("Shopper@Example.com", "shopper@example.com");

    private SubscriptionService CreateService() =>
        new(_billing, new SubscriberLock(), Substitute.For<IAppLogger<SubscriptionService>>());

    [Fact]
    public async Task CreatesCustomerAndSubscription()
    {
        var result = await CreateService().SubscribeAsync(_subscriber, "pro");

        Assert.True(result.Created);
        Assert.Equal("eshopweb:shopper@example.com", Assert.Single(_billing.Customers).Key);
        Assert.Equal("eshopweb:shopper@example.com:pro:1", Assert.Single(_billing.Subscriptions).Key);
    }

    [Fact]
    public async Task ReturnsExistingSubscriptionWhenRepeated()
    {
        var service = CreateService();
        var first = await service.SubscribeAsync(_subscriber, "pro");

        var second = await service.SubscribeAsync(_subscriber with { UserName = "shopper@example.com" }, "PRO");

        Assert.False(second.Created);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task ConcurrentRequestsCreateOneSubscription()
    {
        var service = CreateService();

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => service.SubscribeAsync(_subscriber, "pro")));

        Assert.Single(results, r => r.Created);
        Assert.Single(_billing.Customers);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task ConcurrentRequestsOnSeparateInstancesCreateOneSubscription()
    {
        // Separate locks, as in two processes: only the unique references protect us.
        var results = await Task.WhenAll(Enumerable.Range(0, 4)
            .Select(_ => CreateService().SubscribeAsync(_subscriber, "pro")));

        Assert.Single(results, r => r.Created);
        Assert.Single(results.Select(r => r.Subscription.Id).Distinct());
        Assert.Single(_billing.Customers);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task AllowsSubscribingAgainAfterCancellation()
    {
        var service = CreateService();
        var first = await service.SubscribeAsync(_subscriber, "pro");
        _billing.SetState(first.Subscription.Reference!, "canceled");

        var second = await service.SubscribeAsync(_subscriber, "pro");

        Assert.True(second.Created);
        Assert.EndsWith(":pro:2", second.Subscription.Reference);
    }

    [Theory]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    [InlineData("unpaid")]
    public async Task DoesNotDuplicateARecoverableSubscription(string state)
    {
        var service = CreateService();
        var first = await service.SubscribeAsync(_subscriber, "pro");
        _billing.SetState(first.Subscription.Reference!, state);

        var second = await service.SubscribeAsync(_subscriber, "pro");

        Assert.False(second.Created);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task UnknownPlanCreatesNothing()
    {
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(
            () => CreateService().SubscribeAsync(_subscriber, "missing"));

        Assert.Empty(_billing.Customers);
    }

    [Fact]
    public async Task RefusesPlanThatRequiresAPaymentMethod()
    {
        await Assert.ThrowsAsync<PaymentMethodRequiredException>(
            () => CreateService().SubscribeAsync(_subscriber, "card-only"));

        Assert.Empty(_billing.Subscriptions);
    }

    [Fact]
    public async Task RecoversSubscriptionWhenTheCreateResponseIsLost()
    {
        _billing.LoseNextCreateResponse = true;

        var result = await CreateService().SubscribeAsync(_subscriber, "pro");

        Assert.True(result.Created);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task ListsNothingForAUserWhoNeverSubscribed()
    {
        var subscriptions = await CreateService().ListSubscriptionsAsync(_subscriber);

        Assert.Empty(subscriptions);
        Assert.Empty(_billing.Customers);
    }
}

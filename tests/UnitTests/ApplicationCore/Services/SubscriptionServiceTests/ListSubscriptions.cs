using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class ListSubscriptions
{
    private readonly InMemoryBillingGateway _gateway = new();
    private readonly SubscriptionService _service;

    public ListSubscriptions()
    {
        _service = new SubscriptionService(_gateway, new KeyedAsyncLock(), Substitute.For<IAppLogger<SubscriptionService>>());
    }

    [Fact]
    public async Task ReturnsNothingAndCreatesNothingForAShopperWhoNeverSubscribed()
    {
        var subscriptions = await _service.ListSubscriptionsAsync("demouser@microsoft.com");

        Assert.Empty(subscriptions);
        Assert.Empty(_gateway.Customers);
        Assert.Equal(0, _gateway.CountCalls(nameof(IBillingGateway.CreateCustomerAsync)));
    }

    [Fact]
    public async Task ReturnsOnlyTheShoppersOwnSubscriptionsNewestFirst()
    {
        var demo = new Subscriber("demouser@microsoft.com", "demouser@microsoft.com");
        var admin = new Subscriber("admin@microsoft.com", "admin@microsoft.com");
        var basic = await _service.SubscribeAsync(demo, "basic-plan");
        await Task.Delay(5);
        var pro = await _service.SubscribeAsync(demo, "eshop-pro");
        await _service.SubscribeAsync(admin, "eshop-pro");
        _gateway.Cancel(basic.Subscription.Id);

        var subscriptions = await _service.ListSubscriptionsAsync("DEMOUSER@microsoft.com");

        Assert.Equal(new[] { pro.Subscription.Id, basic.Subscription.Id }, subscriptions.Select(s => s.Id));
        Assert.Equal(SubscriptionStates.Canceled, subscriptions[1].State);
    }
}

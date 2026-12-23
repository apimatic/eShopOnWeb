using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class ListSubscriptions
{
    private readonly FakeBillingGateway _gateway = new();
    private readonly SubscriptionService _service;

    public ListSubscriptions()
    {
        _service = new SubscriptionService(_gateway, new SubscriptionRequestCoordinator(), Substitute.For<IAppLogger<SubscriptionService>>());
    }

    [Fact]
    public async Task ReturnsEmptyAndCreatesNothingForShopperWithoutBillingCustomer()
    {
        var subscriptions = await _service.ListSubscriptionsAsync("nobody@example.com");

        Assert.Empty(subscriptions);
        Assert.Empty(_gateway.Customers);
    }

    [Fact]
    public async Task ReturnsOnlyTheShoppersSubscriptionsNewestFirst()
    {
        var mine = _gateway.AddCustomer("eshop-buyer-me@example.com");
        var theirs = _gateway.AddCustomer("eshop-buyer-them@example.com");
        var older = _gateway.AddSubscription(mine.Id, "basic", "canceled", DateTimeOffset.UtcNow.AddDays(-30));
        var newer = _gateway.AddSubscription(mine.Id, "pro", "active", DateTimeOffset.UtcNow);
        _gateway.AddSubscription(theirs.Id, "pro");

        var subscriptions = await _service.ListSubscriptionsAsync("Me@Example.com");

        Assert.Equal(new[] { newer.Id, older.Id }, subscriptions.Select(s => s.Id));
    }

    [Fact]
    public async Task ListPlansReturnsCheapestFirst()
    {
        var plans = await _service.ListPlansAsync();

        Assert.Equal(new[] { "card-only", "basic", "pro" }, plans.Select(p => p.Handle));
    }
}

using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class ListSubscriptions
{
    private const string Reference = "demouser@microsoft.com";

    private readonly FakeBillingGateway _gateway = new();

    private SubscriptionService CreateService() =>
        new(_gateway, new KeyedAsyncLock(), new RejectedAttemptLedger(), Substitute.For<IAppLogger<SubscriptionService>>());

    [Fact]
    public async Task ReturnsEmptyAndCreatesNothingForAUserWithoutBillingCustomer()
    {
        var subscriptions = await CreateService().ListSubscriptionsAsync(Reference);

        Assert.Empty(subscriptions);
        Assert.Equal(0, _gateway.CustomerCount);
        Assert.Equal(0, _gateway.CountCalls(nameof(IBillingGateway.CreateCustomerAsync)));
    }

    [Fact]
    public async Task ReturnsOnlyTheCallersSubscriptions()
    {
        var mine = _gateway.SeedCustomer(Reference);
        var theirs = _gateway.SeedCustomer("someone-else@example.com");
        var expected = _gateway.SeedSubscription(mine.Id, "eshop-pro", SubscriptionStates.Active);
        _gateway.SeedSubscription(theirs.Id, "eshop-pro", SubscriptionStates.Active);

        var subscriptions = await CreateService().ListSubscriptionsAsync(Reference);

        Assert.Equal(expected.Id, Assert.Single(subscriptions).Id);
    }

    [Fact]
    public async Task ListsLiveSubscriptionsFirstThenMostRecent()
    {
        var customer = _gateway.SeedCustomer(Reference);
        var now = DateTimeOffset.UtcNow;
        var oldCanceled = _gateway.SeedSubscription(customer.Id, "eshop-pro", SubscriptionStates.Canceled, now.AddDays(-30));
        var recentCanceled = _gateway.SeedSubscription(customer.Id, "eshop-pro", SubscriptionStates.Canceled, now.AddDays(-1));
        var olderLive = _gateway.SeedSubscription(customer.Id, "basic-plan", SubscriptionStates.Active, now.AddDays(-10));
        var newerLive = _gateway.SeedSubscription(customer.Id, "eshop-pro", SubscriptionStates.Active, now.AddDays(-5));

        var subscriptions = await CreateService().ListSubscriptionsAsync(Reference);

        Assert.Equal(new[] { newerLive.Id, olderLive.Id, recentCanceled.Id, oldCanceled.Id }, subscriptions.Select(s => s.Id));
    }
}

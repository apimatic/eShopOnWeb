using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class ListSubscriptions : SubscriptionServiceTestBase
{
    [Fact]
    public async Task ReturnsEmptyAndCreatesNothingWhenUserHasNoBillingCustomer()
    {
        Gateway.FindCustomerByReferenceAsync(UserName, default).ReturnsForAnyArgs((BillingCustomer?)null);

        var subscriptions = await Service.ListSubscriptionsAsync(UserName);

        Assert.Empty(subscriptions);
        await Gateway.DidNotReceiveWithAnyArgs().CreateCustomerAsync(default!, default);
        await Gateway.DidNotReceiveWithAnyArgs().ListCustomerSubscriptionsAsync(default, default);
    }

    [Fact]
    public async Task ReturnsAllSubscriptionsNewestFirstIncludingEndedOnes()
    {
        GivenExistingCustomer(
            Subscription(900, "basic", "canceled", createdDaysAgo: 90),
            Subscription(902, "pro", "active", createdDaysAgo: 1),
            Subscription(901, "basic", "expired", createdDaysAgo: 30));

        var subscriptions = await Service.ListSubscriptionsAsync(UserName);

        Assert.Equal(new long[] { 902, 901, 900 }, subscriptions.Select(s => s.Id));
    }

    [Fact]
    public async Task ThrowsSubscriberNotFoundForUnknownUser()
    {
        await Assert.ThrowsAsync<SubscriberNotFoundException>(() => Service.ListSubscriptionsAsync("ghost@example.com"));
    }
}

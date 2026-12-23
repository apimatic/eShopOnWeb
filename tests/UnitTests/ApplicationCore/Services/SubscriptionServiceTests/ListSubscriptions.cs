using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class ListSubscriptions
{
    private const string BuyerId = "shopper@example.com";

    private readonly ISubscriptionBillingGateway _gateway = Substitute.For<ISubscriptionBillingGateway>();
    private readonly SubscriptionService _service;

    public ListSubscriptions()
    {
        _service = new SubscriptionService(_gateway, new KeyedAsyncLock(), Substitute.For<IAppLogger<SubscriptionService>>());
    }

    [Fact]
    public async Task ReturnsEmptyWhenBuyerHasNoBillingCustomer()
    {
        _gateway.FindCustomerByReferenceAsync(BuyerId, Arg.Any<CancellationToken>()).Returns((BillingCustomer?)null);

        var subscriptions = await _service.ListSubscriptionsAsync(BuyerId);

        Assert.Empty(subscriptions);
        await _gateway.DidNotReceive().ListCustomerSubscriptionsAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
        await _gateway.DidNotReceive().CreateCustomerAsync(Arg.Any<NewBillingCustomer>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReturnsTheBuyersSubscriptionsNewestFirst()
    {
        _gateway.FindCustomerByReferenceAsync(BuyerId, Arg.Any<CancellationToken>())
            .Returns(new BillingCustomer(501, BuyerId, BuyerId));
        _gateway.ListCustomerSubscriptionsAsync(501, Arg.Any<CancellationToken>()).Returns(new[]
        {
            new BillingSubscription { Id = 1, State = "canceled", CreatedAt = DateTimeOffset.UnixEpoch.AddDays(1) },
            new BillingSubscription { Id = 3, State = "active", CreatedAt = DateTimeOffset.UnixEpoch.AddDays(3) },
            new BillingSubscription { Id = 2, State = "active", CreatedAt = DateTimeOffset.UnixEpoch.AddDays(2) }
        });

        var subscriptions = await _service.ListSubscriptionsAsync(BuyerId);

        Assert.Equal(new long[] { 3, 2, 1 }, subscriptions.Select(s => s.Id));
    }
}

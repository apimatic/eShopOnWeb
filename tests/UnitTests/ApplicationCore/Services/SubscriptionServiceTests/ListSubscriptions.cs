using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class ListSubscriptions
{
    private readonly Shopper _shopper = new("shopper@example.com", "shopper@example.com");
    private readonly IBillingGateway _gateway = Substitute.For<IBillingGateway>();
    private readonly SubscriptionService _service;

    public ListSubscriptions()
    {
        _service = new SubscriptionService(_gateway, Substitute.For<IAppLogger<SubscriptionService>>());
    }

    [Fact]
    public async Task ReturnsNothingForShopperUnknownToBilling()
    {
        _gateway.FindCustomerAsync("", default).ReturnsForAnyArgs((long?)null);

        Assert.Empty(await _service.ListSubscriptionsAsync(_shopper));
    }

    [Fact]
    public async Task ReturnsNewestFirst()
    {
        var now = DateTimeOffset.UtcNow;
        _gateway.FindCustomerAsync("", default).ReturnsForAnyArgs(7);
        _gateway.ListSubscriptionsAsync(7, default).ReturnsForAnyArgs(new[]
        {
            new BillingSubscription { Id = 1, State = "canceled", CreatedAt = now.AddDays(-2) },
            new BillingSubscription { Id = 2, State = "active", CreatedAt = now }
        });

        var subscriptions = await _service.ListSubscriptionsAsync(_shopper);

        Assert.Equal(new long[] { 2, 1 }, subscriptions.Select(s => s.Id));
    }

    [Fact]
    public void BillsNextAtEndOfPeriodWhenNoAssessmentIsScheduledYet()
    {
        var periodEnd = DateTimeOffset.UtcNow.AddMonths(1);
        var subscription = new BillingSubscription { Id = 1, State = "active", CurrentPeriodEndsAt = periodEnd };

        Assert.Equal(periodEnd, subscription.NextBillingDate);
    }

    [Theory]
    [InlineData("active", false, true)]
    [InlineData("past_due", false, true)]
    [InlineData("active", true, false)]
    [InlineData("canceled", false, false)]
    [InlineData("on_hold", false, false)]
    public void ReportsNextBillingDateOnlyWhenBillingIsDue(string state, bool cancelAtEndOfPeriod, bool expected)
    {
        var subscription = new BillingSubscription
        {
            Id = 1,
            State = state,
            CancelAtEndOfPeriod = cancelAtEndOfPeriod,
            NextAssessmentAt = DateTimeOffset.UtcNow
        };

        Assert.Equal(expected, subscription.NextBillingDate.HasValue);
    }
}

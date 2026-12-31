using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class NextBillingDate
{
    private static readonly DateTimeOffset Date = new(2027, 2, 1, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("active", false, true)]
    [InlineData("active", true, false)]
    [InlineData("canceled", false, false)]
    public void IsOnlyReportedWhenFurtherBillingIsScheduled(string state, bool cancelAtEndOfPeriod, bool expected)
    {
        var subscription = new CustomerSubscription
        {
            Id = 1, State = state, NextAssessmentAt = Date, CancelAtEndOfPeriod = cancelAtEndOfPeriod
        };

        Assert.Equal(expected ? Date : null, subscription.NextBillingDate);
    }
}

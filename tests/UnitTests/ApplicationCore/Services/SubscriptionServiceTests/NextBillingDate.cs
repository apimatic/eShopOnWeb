using Microsoft.eShopWeb.ApplicationCore.Billing;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class NextBillingDate
{
    private static readonly DateTimeOffset _periodEnd = new(2030, 2, 1, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("active", false, true)]
    [InlineData("past_due", false, true)]
    [InlineData("active", true, false)]
    [InlineData("canceled", false, false)]
    [InlineData("on_hold", false, false)]
    public void IsOnlySetWhenBillingIsScheduled(string state, bool cancelAtEndOfPeriod, bool expected)
    {
        var retryDate = _periodEnd.AddDays(-3);
        var subscription = new Subscription
        {
            State = state,
            CancelAtEndOfPeriod = cancelAtEndOfPeriod,
            CurrentPeriodEndsAt = _periodEnd,
            NextAssessmentAt = retryDate
        };

        Assert.Equal(expected ? retryDate : null, subscription.NextBillingDate);
    }
}

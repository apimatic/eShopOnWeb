using Microsoft.eShopWeb.ApplicationCore.Billing;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Billing;

public class BillingModelTests
{
    private static readonly DateTimeOffset _date = new(2027, 1, 31, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void BillingReferenceIgnoresCasingAndDiffersBetweenUsers()
    {
        var reference = new Subscriber("shopper@example.com", "a@example.com").BillingReference;

        Assert.Equal(reference, new Subscriber("Shopper@Example.com", "b@example.com").BillingReference);
        Assert.NotEqual(reference, new Subscriber("shopper2@example.com", "a@example.com").BillingReference);
    }

    [Theory]
    [InlineData("active", false, true)]
    [InlineData("past_due", false, true)]
    [InlineData("active", true, false)]
    [InlineData("canceled", false, false)]
    [InlineData("expired", false, false)]
    [InlineData("on_hold", false, false)]
    public void NextBillingIsOnlyReportedWhenBillingWillHappen(string state, bool cancelAtEndOfPeriod, bool expected)
    {
        var subscription = new CustomerSubscription
        {
            State = state,
            CancelAtEndOfPeriod = cancelAtEndOfPeriod,
            NextAssessmentAt = _date
        };

        Assert.Equal(expected ? _date : null, subscription.NextBillingAt);
    }
}

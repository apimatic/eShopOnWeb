using Microsoft.eShopWeb.ApplicationCore.Billing;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Billing;

public class BillingModelTests
{
    [Fact]
    public void BillingReferenceIgnoresCasingOfUserName()
        => Assert.Equal(new Subscriber("demo@x.com", "a@x.com").BillingReference, new Subscriber("DEMO@X.com", "b@x.com").BillingReference);

    [Fact]
    public void BillingReferenceDiffersBetweenUsers()
        => Assert.NotEqual(new Subscriber("demo@x.com", "a@x.com").BillingReference, new Subscriber("demo2@x.com", "a@x.com").BillingReference);

    [Theory]
    [InlineData("active", false, true)]
    [InlineData("past_due", false, true)]
    [InlineData("active", true, false)]
    [InlineData("on_hold", false, false)]
    [InlineData("canceled", false, false)]
    public void NextBillingDateIsOnlyGivenWhenThereWillBeOne(string state, bool cancelAtEndOfPeriod, bool expected)
    {
        var subscription = new PlanSubscription { State = state, CancelAtEndOfPeriod = cancelAtEndOfPeriod, NextAssessmentAt = DateTimeOffset.UnixEpoch };

        Assert.Equal(expected, subscription.NextBillingDate.HasValue);
    }
}

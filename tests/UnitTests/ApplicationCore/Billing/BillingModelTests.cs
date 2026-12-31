using Microsoft.eShopWeb.ApplicationCore.Billing;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Billing;

public class BillingModelTests
{
    private static readonly DateTimeOffset _assessment = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("active", false, true)]
    [InlineData("past_due", false, true)]
    [InlineData("active", true, false)]
    [InlineData("on_hold", false, false)]
    [InlineData("canceled", false, false)]
    [InlineData("expired", false, false)]
    public void NextBillingDateIsOnlySetWhenBillingIsScheduled(string state, bool cancelAtEndOfPeriod, bool expectDate)
    {
        var subscription = new PlanSubscription { State = state, CancelAtEndOfPeriod = cancelAtEndOfPeriod, NextAssessmentAt = _assessment };

        Assert.Equal(expectDate ? _assessment : null, subscription.NextBillingDate);
    }

    [Fact]
    public void ReferencesIgnoreUserNameCasing()
    {
        Assert.Equal(BillingReferences.ForCustomer("a@b.com"), BillingReferences.ForCustomer("A@B.com"));
        Assert.Equal(BillingReferences.ForSubscription("a@b.com", "gold", 1), BillingReferences.ForSubscription("A@B.com", "Gold", 1));
    }

    [Fact]
    public void OverlongReferencesAreShortenedButStayDistinct()
    {
        var userName = new string('a', 256);

        var first = BillingReferences.ForSubscription(userName, "gold", 1);
        var second = BillingReferences.ForSubscription(userName, "gold", 2);

        Assert.True(first.Length <= 255);
        Assert.NotEqual(first, second);
    }
}

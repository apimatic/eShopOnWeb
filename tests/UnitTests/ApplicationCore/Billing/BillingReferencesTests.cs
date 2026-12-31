using Microsoft.eShopWeb.ApplicationCore.Billing;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Billing;

public class BillingReferencesTests
{
    [Fact]
    public void TreatsUserNamesDifferingOnlyInCasingAsOneCustomer()
    {
        Assert.Equal(BillingReferences.ForCustomer("demo@example.com"), BillingReferences.ForCustomer(" Demo@Example.com"));
        Assert.NotEqual(BillingReferences.ForCustomer("demo@example.com"), BillingReferences.ForCustomer("other@example.com"));
    }

    [Fact]
    public void DoesNotRevealUserName()
    {
        Assert.DoesNotContain("demo", BillingReferences.ForCustomer("demo@example.com"));
    }

    [Fact]
    public void ContinuesAfterHighestSequenceNumberOfSamePlan()
    {
        var first = Next("gold");
        var ninth = Subscription(first[..^1] + "9");

        Assert.EndsWith("-1", first);
        Assert.EndsWith("-10", Next("gold", ninth, Subscription(first), Subscription(null)));
        Assert.EndsWith("-1", Next("silver", ninth));
    }

    private static string Next(string plan, params CustomerSubscription[] existing) =>
        BillingReferences.ForNextSubscription("demo@example.com", plan, existing);

    private static CustomerSubscription Subscription(string? reference) =>
        new(1, reference, "gold", null, null, null, null, null, "canceled", true, false, null, null);
}

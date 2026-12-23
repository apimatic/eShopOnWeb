using Microsoft.eShopWeb.ApplicationCore.Billing;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Billing;

public class BillingReferencesTests
{
    [Theory]
    [InlineData("demouser@microsoft.com")]
    [InlineData("DemoUser@Microsoft.com")]
    [InlineData("  demouser@microsoft.com ")]
    public void CustomerReferenceIsTheSameHoweverTheUserNameWasTyped(string userName)
    {
        Assert.Equal("eshop:demouser@microsoft.com", BillingReferences.ForCustomer(userName));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void CustomerReferenceRequiresAUserName(string? userName)
    {
        Assert.Throws<ArgumentException>(() => BillingReferences.ForCustomer(userName!));
    }

    [Fact]
    public void SubscriptionReferenceCombinesCustomerPlanAndGeneration()
    {
        var reference = BillingReferences.ForSubscription("eshop:demouser@microsoft.com", "Eshop-Pro", 2);

        Assert.Equal("eshop:demouser@microsoft.com:eshop-pro:2", reference);
    }

    [Theory]
    [InlineData("eshop:a@b.c:pro:1", 1)]
    [InlineData("ESHOP:A@B.C:PRO:12", 12)]
    [InlineData("eshop:a@b.c:pro:", null)]
    [InlineData("eshop:a@b.c:pro:x", null)]
    [InlineData("eshop:a@b.c:pro-plus:1", null)]
    [InlineData("eshop:other@b.c:pro:1", null)]
    [InlineData("something-else", null)]
    [InlineData(null, null)]
    public void GenerationIsReadOnlyFromReferencesOfTheSameCustomerAndPlan(string? reference, int? expected)
    {
        Assert.Equal(expected, BillingReferences.GenerationOf(reference, "eshop:a@b.c", "pro"));
    }
}

using Microsoft.eShopWeb.ApplicationCore.Billing;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.BillingTests;

public class BillingReferencesTests
{
    [Fact]
    public void CustomerReferenceIsAStoredContract()
    {
        // Existing customers are found by this value. If this test fails, the change orphans them.
        Assert.Equal("eshop-4db39971dfefe8fd2a78bcf58e5ad1d6", BillingReferences.ForCustomer("demouser@microsoft.com"));
    }

    [Fact]
    public void CustomerReferenceIgnoresCasingAndHidesTheUserName()
    {
        var reference = BillingReferences.ForCustomer(" DemoUser@Microsoft.com ");

        Assert.Equal(BillingReferences.ForCustomer("demouser@microsoft.com"), reference);
        Assert.DoesNotContain("demouser", reference, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void NextGenerationFollowsTheHighestOfThisPlanOnly()
    {
        var customer = BillingReferences.ForCustomer("a@b.c");
        var existing = new[]
        {
            WithReference(BillingReferences.ForSubscription(customer, "pro", 1)),
            WithReference(BillingReferences.ForSubscription(customer, "pro", 4)),
            WithReference(BillingReferences.ForSubscription(customer, "basic", 9)),
            WithReference("made-by-hand"),
            WithReference(null)
        };

        Assert.Equal(5, BillingReferences.NextGeneration(customer, "pro", existing));
        Assert.Equal(1, BillingReferences.NextGeneration(customer, "other", existing));
    }

    private static CustomerSubscription WithReference(string? reference) =>
        new(1, reference, null, null, null, null, null, null, "active", false, false, null, null);
}

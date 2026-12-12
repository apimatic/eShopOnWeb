using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MaxioConfigurationTest
{
    private static MaxioOptions Valid() => new()
    {
        ApiKey = "test-api-key",
        Subdomain = "my-site",
        ProductFamilyHandle = "family",
    };

    [TestMethod]
    public void AcceptsSubdomainOrBaseUrl()
    {
        var validator = new MaxioOptionsValidator();

        Assert.IsTrue(validator.Validate(null, Valid()).Succeeded);
        var withBaseUrl = Valid();
        withBaseUrl.Subdomain = null;
        withBaseUrl.BaseUrl = "https://billing.example.com";
        Assert.IsTrue(validator.Validate(null, withBaseUrl).Succeeded);
    }

    [TestMethod]
    public void RefusesBlankSecretsAndMalformedHosts()
    {
        var validator = new MaxioOptionsValidator();

        var blankKey = Valid();
        blankKey.ApiKey = "   ";
        var noFamily = Valid();
        noFamily.ProductFamilyHandle = "";
        var noHost = Valid();
        noHost.Subdomain = null;
        var urlAsSubdomain = Valid();
        urlAsSubdomain.Subdomain = "https://evil.example.com/x";
        var plainHttp = Valid();
        plainHttp.BaseUrl = "http://billing.example.com";

        foreach (var options in new[] { blankKey, noFamily, noHost, urlAsSubdomain, plainHttp })
        {
            var result = validator.Validate(null, options);
            Assert.IsTrue(result.Failed);
            StringAssert.Contains(result.FailureMessage, "Maxio:");
        }

        // The failure names the setting, never its value.
        Assert.IsFalse(validator.Validate(null, urlAsSubdomain).FailureMessage.Contains("evil.example.com"));
    }

    [TestMethod]
    public void ReferenceKeysAreStableOpaqueAndCaseInsensitive()
    {
        var key = MaxioReferences.CustomerKey("demouser@microsoft.com");

        Assert.AreEqual(key, MaxioReferences.CustomerKey("  DemoUser@Microsoft.com "));
        Assert.AreNotEqual(key, MaxioReferences.CustomerKey("admin@microsoft.com"));
        Assert.IsFalse(key.Contains("demouser"), "no personal data in Maxio references");
        Assert.AreEqual($"{key}-plan-eshop-pro", MaxioReferences.SubscriptionKey(key, "eshop-pro"));
    }

    [TestMethod]
    public void CustomerNamesAreNeverBlank()
    {
        Assert.AreEqual(("Jane", "Doe"), MaxioReferences.NamesFromEmail("jane.doe@example.com"));
        Assert.AreEqual(("Demouser", "Customer"), MaxioReferences.NamesFromEmail("demouser@microsoft.com"));
        Assert.AreEqual(("eShop", "Customer"), MaxioReferences.NamesFromEmail("@example.com"));
    }
}

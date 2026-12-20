using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MaxioSettingsTest
{
    [TestMethod]
    public void DerivesUsHostFromSubdomain()
    {
        var settings = new MaxioSettings { Subdomain = "test-site" };

        Assert.AreEqual("https://test-site.chargify.com/", settings.ResolveBaseAddress("US"));
    }

    [TestMethod]
    public void DerivesEuHostFromSubdomain()
    {
        var settings = new MaxioSettings { Subdomain = "test-site" };

        Assert.AreEqual("https://test-site.ebilling.maxio.com/", settings.ResolveBaseAddress("EU"));
    }

    [TestMethod]
    public void UsesBaseUrlOverrideVerbatim()
    {
        const string baseUrl = "https://proxy.example.com/maxio/";
        var settings = new MaxioSettings { Subdomain = "test-site", BaseUrl = baseUrl };

        Assert.AreEqual(baseUrl, settings.ResolveBaseAddress("US"));
    }

    [TestMethod]
    public void BaseUrlCanReplaceSubdomainInConfiguration()
    {
        var settings = new MaxioSettings
        {
            ApiKey = "test-key",
            ProductFamilyHandle = "test-family",
            BaseUrl = "https://proxy.example.com/maxio/"
        };

        Assert.IsTrue(settings.IsConfigured);
        Assert.AreEqual("https://proxy.example.com/maxio/", settings.ResolveBaseAddress("US"));
    }
}

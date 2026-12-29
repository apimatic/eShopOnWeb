using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MaxioSettingsValidatorTests
{
    private static MaxioSettings Valid() => new() { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "f" };
    private static bool Ok(MaxioSettings s) => new MaxioSettingsValidator().Validate(null, s).Succeeded;

    [TestMethod]
    public void AcceptsCompleteSettings() => Assert.IsTrue(Ok(Valid()));

    [TestMethod]
    public void RejectsBlankApiKey()
    {
        var s = Valid(); s.ApiKey = " ";
        Assert.IsFalse(Ok(s));
    }

    [TestMethod]
    public void RejectsMissingFamily()
    {
        var s = Valid(); s.ProductFamilyHandle = null;
        Assert.IsFalse(Ok(s));
    }

    [TestMethod]
    public void SubdomainNotNeededWhenBaseUrlSet()
    {
        var s = Valid(); s.Subdomain = null; s.BaseUrl = "https://example.test";
        Assert.IsTrue(Ok(s));
    }

    [TestMethod]
    public void RejectsSubdomainAndBaseUrlBothMissing()
    {
        var s = Valid(); s.Subdomain = null;
        Assert.IsFalse(Ok(s));
    }

    [TestMethod]
    public void RejectsMalformedBaseUrl()
    {
        var s = Valid(); s.BaseUrl = "not a url";
        Assert.IsFalse(Ok(s));
    }
}

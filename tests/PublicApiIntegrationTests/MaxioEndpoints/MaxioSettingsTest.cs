using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.MaxioEndpoints;

[TestClass]
public class MaxioSettingsTest
{
    private static MaxioSettings Valid() => new()
    {
        ApiKey = "a-key",
        Subdomain = "a-site",
        Environment = "US",
    };

    [TestMethod]
    public void AcceptsCompleteSettings()
    {
        Assert.AreEqual(0, MaxioSettings.Validate(Valid()).Length);
    }

    [TestMethod]
    public void RefusesEachBlankPart()
    {
        var noKey = Valid();
        noKey.ApiKey = " ";
        var noSite = Valid();
        noSite.Subdomain = null;
        var noEnvironment = Valid();
        noEnvironment.Environment = "";

        Assert.AreEqual(1, MaxioSettings.Validate(noKey).Length);
        Assert.AreEqual(1, MaxioSettings.Validate(noSite).Length);
        Assert.AreEqual(1, MaxioSettings.Validate(noEnvironment).Length);
    }

    [TestMethod]
    public void RefusesUnknownEnvironmentAndBadBaseUrl()
    {
        var s = Valid();
        s.Environment = "MARS";
        Assert.AreEqual(1, MaxioSettings.Validate(s).Length);

        s = Valid();
        s.BaseUrl = "not a url";
        Assert.AreEqual(1, MaxioSettings.Validate(s).Length);

        s.BaseUrl = "https://example.invalid";
        Assert.AreEqual(0, MaxioSettings.Validate(s).Length);
    }
}

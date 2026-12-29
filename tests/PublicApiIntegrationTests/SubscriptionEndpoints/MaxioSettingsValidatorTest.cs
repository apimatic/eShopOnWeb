using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MaxioSettingsValidatorTest
{
    private static MaxioSettings Valid() => new() { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "f" };

    [TestMethod]
    public void AcceptsCompleteSettingsWithoutBaseUrl()
        => Assert.IsTrue(new MaxioSettingsValidator().Validate(null, Valid()).Succeeded);

    [TestMethod]
    public void RejectsBlankRequiredValues()
    {
        var v = new MaxioSettingsValidator();
        Assert.IsTrue(v.Validate(null, new MaxioSettings { ApiKey = " ", Subdomain = "s", ProductFamilyHandle = "f" }).Failed);
        Assert.IsTrue(v.Validate(null, new MaxioSettings { ApiKey = "k", Subdomain = null, ProductFamilyHandle = "f" }).Failed);
        Assert.IsTrue(v.Validate(null, new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "" }).Failed);
    }

    [TestMethod]
    public void RejectsMalformedBaseUrlButTreatsBlankAsUnset()
    {
        var s = Valid();
        s.BaseUrl = "not a url";
        Assert.IsTrue(new MaxioSettingsValidator().Validate(null, s).Failed);
        s.BaseUrl = "  ";
        Assert.IsTrue(new MaxioSettingsValidator().Validate(null, s).Succeeded);
    }
}

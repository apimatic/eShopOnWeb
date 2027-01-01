using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MaxioSettingsValidatorTests
{
    private static MaxioSettings Valid() => new() { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "f" };

    [TestMethod]
    public void AcceptsCompleteSettingsWithoutBaseUrl() =>
        Assert.IsTrue(new MaxioSettingsValidator().Validate(null, Valid()).Succeeded);

    [TestMethod]
    public void RejectsBlankRequiredKeys()
    {
        var s = Valid(); s.ApiKey = " ";
        Assert.IsTrue(new MaxioSettingsValidator().Validate(null, s).Failed);
        s = Valid(); s.ProductFamilyHandle = null;
        Assert.IsTrue(new MaxioSettingsValidator().Validate(null, s).Failed);
    }

    [TestMethod]
    public void RejectsRelativeBaseUrl()
    {
        var s = Valid(); s.BaseUrl = "not-a-url";
        Assert.IsTrue(new MaxioSettingsValidator().Validate(null, s).Failed);
    }
}

using System.Linq;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MaxioSettingsValidatorTest
{
    private static MaxioSettings Valid() => new()
    {
        ApiKey = "placeholder",
        Subdomain = "my-site",
        ProductFamilyHandle = "family",
    };

    [TestMethod]
    public void AcceptsCompleteSettings() =>
        Assert.IsTrue(new MaxioSettingsValidator().Validate(null, Valid()).Succeeded);

    [TestMethod]
    public void AcceptsBaseUrlInsteadOfSubdomain()
    {
        var settings = Valid();
        settings.Subdomain = null;
        settings.BaseUrl = "https://billing-proxy.example.com";

        Assert.IsTrue(new MaxioSettingsValidator().Validate(null, settings).Succeeded);
    }

    [DataTestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("   ")]
    public void RefusesBlankApiKeyAndNamesTheKey(string? apiKey)
    {
        var settings = Valid();
        settings.ApiKey = apiKey;

        var result = new MaxioSettingsValidator().Validate(null, settings);

        Assert.IsTrue(result.Failed);
        Assert.IsTrue(result.Failures!.Any(f => f.Contains("Maxio:ApiKey")));
    }

    [TestMethod]
    public void RefusesMissingFamilyAndAddress()
    {
        var result = new MaxioSettingsValidator().Validate(null, new MaxioSettings { ApiKey = "placeholder" });

        Assert.IsTrue(result.Failed);
        Assert.IsTrue(result.Failures!.Any(f => f.Contains("Maxio:ProductFamilyHandle")));
        Assert.IsTrue(result.Failures!.Any(f => f.Contains("Maxio:Subdomain")));
    }

    [TestMethod]
    public void RefusesRelativeBaseUrlAndUnknownRegion()
    {
        var settings = Valid();
        settings.BaseUrl = "not a url";
        settings.Environment = "APAC";

        var result = new MaxioSettingsValidator().Validate(null, settings);

        Assert.IsTrue(result.Failures!.Any(f => f.Contains("Maxio:BaseUrl")));
        Assert.IsTrue(result.Failures!.Any(f => f.Contains("Maxio:Environment")));
    }
}

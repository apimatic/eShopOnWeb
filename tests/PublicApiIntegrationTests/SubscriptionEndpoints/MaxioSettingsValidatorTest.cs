using System.Linq;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MaxioSettingsValidatorTest
{
    private static readonly MaxioSettingsValidator Validator = new();

    private static MaxioSettings Valid() => new()
    {
        ApiKey = "placeholder",
        Subdomain = "site",
        ProductFamilyHandle = "family",
    };

    [TestMethod]
    public void AcceptsCompleteSettings()
    {
        Assert.IsTrue(Validator.Validate(null, Valid()).Succeeded);
    }

    [TestMethod]
    public void BaseUrlReplacesTheSubdomain()
    {
        var settings = Valid();
        settings.Subdomain = null;
        settings.BaseUrl = "https://billing-proxy.example.test";

        Assert.IsTrue(Validator.Validate(null, settings).Succeeded);
    }

    [DataTestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("   ")]
    public void RefusesMissingOrBlankApiKeyWithoutEchoingAValue(string? apiKey)
    {
        var settings = Valid();
        settings.ApiKey = apiKey;

        var result = Validator.Validate(null, settings);

        Assert.IsTrue(result.Failed);
        Assert.IsTrue(result.Failures!.Any(f => f.Contains("Maxio:ApiKey")));
    }

    [TestMethod]
    public void RefusesMissingProductFamilyHandle()
    {
        var settings = Valid();
        settings.ProductFamilyHandle = " ";

        Assert.IsTrue(Validator.Validate(null, settings).Failures!.Any(f => f.Contains("Maxio:ProductFamilyHandle")));
    }

    [TestMethod]
    public void RefusesMissingSubdomainWhenNoBaseUrl()
    {
        var settings = Valid();
        settings.Subdomain = null;

        Assert.IsTrue(Validator.Validate(null, settings).Failures!.Any(f => f.Contains("Maxio:Subdomain")));
    }

    [TestMethod]
    public void RefusesARelativeBaseUrl()
    {
        var settings = Valid();
        settings.BaseUrl = "not-a-url";

        Assert.IsTrue(Validator.Validate(null, settings).Failures!.Any(f => f.Contains("Maxio:BaseUrl")));
    }
}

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
        Subdomain = "my-site",
        ProductFamilyHandle = "family",
    };

    [TestMethod]
    public void AcceptsCompleteSettings() => Assert.IsTrue(Validator.Validate(null, Valid()).Succeeded);

    [TestMethod]
    public void RejectsBlankApiKeyWithoutEchoingAValue()
    {
        var settings = Valid();
        settings.ApiKey = "   ";

        var result = Validator.Validate(null, settings);

        Assert.IsTrue(result.Failed);
        Assert.IsTrue(result.Failures!.Single().StartsWith("Maxio:ApiKey is not configured"));
    }

    [TestMethod]
    public void RequiresTheProductFamilyHandle()
    {
        var settings = Valid();
        settings.ProductFamilyHandle = null;

        Assert.IsTrue(Validator.Validate(null, settings).Failed);
    }

    [TestMethod]
    public void BaseUrlReplacesTheSubdomainRequirement()
    {
        var settings = Valid();
        settings.Subdomain = null;
        settings.BaseUrl = "https://billing-proxy.example.com";

        Assert.IsTrue(Validator.Validate(null, settings).Succeeded);
    }

    [TestMethod]
    public void RejectsSubdomainMissingWithoutBaseUrl()
    {
        var settings = Valid();
        settings.Subdomain = "";

        Assert.IsTrue(Validator.Validate(null, settings).Failed);
    }

    [TestMethod]
    public void RejectsARelativeBaseUrl()
    {
        var settings = Valid();
        settings.BaseUrl = "not a url";

        Assert.IsTrue(Validator.Validate(null, settings).Failed);
    }

    [TestMethod]
    public void RejectsAFullHostAsSubdomain()
    {
        var settings = Valid();
        settings.Subdomain = "my-site.chargify.com";

        Assert.IsTrue(Validator.Validate(null, settings).Failed);
    }
}

using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MaxioSettingsValidatorTest
{
    private static readonly MaxioSettingsValidator Validator = new();

    [TestMethod]
    public void AcceptsSubdomainConfiguration()
    {
        var result = Validator.Validate(null, new MaxioSettings { ApiKey = "k", Subdomain = "site", ProductFamilyHandle = "f" });
        Assert.IsTrue(result.Succeeded);
    }

    [TestMethod]
    public void AcceptsBaseUrlInsteadOfSubdomain()
    {
        var result = Validator.Validate(null, new MaxioSettings { ApiKey = "k", BaseUrl = "https://proxy.test", ProductFamilyHandle = "f" });
        Assert.IsTrue(result.Succeeded);
    }

    [TestMethod]
    public void RejectsMissingSettingsNamingTheKeysNotTheValues()
    {
        var result = Validator.Validate(null, new MaxioSettings { ApiKey = "  ", Subdomain = null, ProductFamilyHandle = "" });

        Assert.IsTrue(result.Failed);
        StringAssert.Contains(result.FailureMessage, "Maxio:ApiKey");
        StringAssert.Contains(result.FailureMessage, "Maxio:Subdomain");
        StringAssert.Contains(result.FailureMessage, "Maxio:ProductFamilyHandle");
    }

    [TestMethod]
    public void RejectsMalformedBaseUrlAndEnvironment()
    {
        var result = Validator.Validate(null, new MaxioSettings { ApiKey = "k", BaseUrl = "not a url", ProductFamilyHandle = "f", Environment = "MARS" });

        Assert.IsTrue(result.Failed);
        StringAssert.Contains(result.FailureMessage, "Maxio:BaseUrl");
        StringAssert.Contains(result.FailureMessage, "Maxio:Environment");
    }
}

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
        var result = Validator.Validate(null, new MaxioSettings { ApiKey = "k", Subdomain = "site", ProductFamilyHandle = "fam" });
        Assert.IsTrue(result.Succeeded);
    }

    [TestMethod]
    public void BaseUrlReplacesTheSubdomain()
    {
        var result = Validator.Validate(null, new MaxioSettings { ApiKey = "k", BaseUrl = "https://billing.example.com", ProductFamilyHandle = "fam" });
        Assert.IsTrue(result.Succeeded);
    }

    [TestMethod]
    public void RejectsBlankValuesAndNamesTheKeysButNotTheValues()
    {
        var result = Validator.Validate(null, new MaxioSettings { ApiKey = "  ", Subdomain = "", ProductFamilyHandle = null });

        Assert.IsTrue(result.Failed);
        StringAssert.Contains(result.FailureMessage, "Maxio:ApiKey");
        StringAssert.Contains(result.FailureMessage, "Maxio:Subdomain");
        StringAssert.Contains(result.FailureMessage, "Maxio:ProductFamilyHandle");
    }

    [TestMethod]
    public void RejectsARelativeBaseUrl()
    {
        var result = Validator.Validate(null, new MaxioSettings { ApiKey = "k", BaseUrl = "not a url", ProductFamilyHandle = "fam" });
        Assert.IsTrue(result.Failed);
        StringAssert.Contains(result.FailureMessage, "Maxio:BaseUrl");
    }
}

using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Maxio;

[TestClass]
public class MaxioSettingsTest
{
    [TestMethod]
    public void BaseUrlIsDerivedFromSubdomainWhenOverrideIsAbsent()
    {
        var settings = new MaxioSettings { Subdomain = "my-site" };

        Assert.AreEqual("https://my-site.chargify.com", settings.ResolveBaseUrl());
    }

    [TestMethod]
    public void BaseUrlOverrideIsUsedVerbatim()
    {
        var settings = new MaxioSettings { Subdomain = "ignored", BaseUrl = "https://custom.example.test/api/" };

        Assert.AreEqual("https://custom.example.test/api/", settings.ResolveBaseUrl());
    }

    [TestMethod]
    public void ValidationRequiresCredentialsAndFamilyOrBaseUrl()
    {
        var validator = new MaxioSettingsValidator();

        var missing = validator.Validate(null, new MaxioSettings());
        Assert.IsTrue(missing.Failed);
        StringAssert.Contains(missing.FailureMessage, "Maxio:ApiKey");
        StringAssert.Contains(missing.FailureMessage, "Maxio:Subdomain");

        var overridden = validator.Validate(null, new MaxioSettings
        {
            ApiKey = "test-key",
            ProductFamilyHandle = "family",
            BaseUrl = "https://custom.example.test"
        });
        Assert.IsTrue(overridden.Succeeded);
    }
}

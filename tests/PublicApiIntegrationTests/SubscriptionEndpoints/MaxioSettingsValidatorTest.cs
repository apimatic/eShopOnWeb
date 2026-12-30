using System.Linq;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MaxioSettingsValidatorTest
{
    private static MaxioSettings Valid() => new()
    {
        ApiKey = "k",
        Subdomain = "site",
        ProductFamilyHandle = "family",
    };

    [TestMethod]
    public void AcceptsCompleteSettings()
    {
        Assert.IsTrue(new MaxioSettingsValidator().Validate(null, Valid()).Succeeded);
    }

    [DataTestMethod]
    [DataRow(nameof(MaxioSettings.ApiKey), "Maxio:ApiKey")]
    [DataRow(nameof(MaxioSettings.Subdomain), "Maxio:Subdomain")]
    [DataRow(nameof(MaxioSettings.ProductFamilyHandle), "Maxio:ProductFamilyHandle")]
    public void RefusesBlankRequiredValueNamingTheKey(string property, string key)
    {
        var settings = Valid();
        typeof(MaxioSettings).GetProperty(property)!.SetValue(settings, "   ");

        var result = new MaxioSettingsValidator().Validate(null, settings);

        Assert.IsTrue(result.Failed);
        Assert.IsTrue(result.Failures!.Any(f => f.Contains(key)));
    }

    [TestMethod]
    public void BaseUrlOverrideStandsInForSubdomainButMustBeAbsolute()
    {
        var settings = Valid();
        settings.Subdomain = null;
        settings.BaseUrl = "https://proxy.example.com";
        Assert.IsTrue(new MaxioSettingsValidator().Validate(null, settings).Succeeded);

        settings.BaseUrl = "not a url";
        Assert.IsTrue(new MaxioSettingsValidator().Validate(null, settings).Failed);
    }

    [TestMethod]
    public void RefusesUnknownEnvironment()
    {
        var settings = Valid();
        settings.Environment = "MARS";
        Assert.IsTrue(new MaxioSettingsValidator().Validate(null, settings).Failed);
        settings.Environment = "eu";
        Assert.IsTrue(new MaxioSettingsValidator().Validate(null, settings).Succeeded);
    }
}

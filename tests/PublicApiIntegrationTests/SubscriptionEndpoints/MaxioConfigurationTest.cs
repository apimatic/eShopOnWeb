using System;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MaxioConfigurationTest
{
    private static MaxioSettings Valid() => new()
    {
        ApiKey = "k",
        Subdomain = "site",
        ProductFamilyHandle = "family",
    };

    [TestMethod]
    public void ValidSettingsPass()
    {
        Assert.IsTrue(new MaxioSettingsValidator().Validate(null, Valid()).Succeeded);
    }

    [DataTestMethod]
    [DataRow("ApiKey", "Maxio:ApiKey")]
    [DataRow("ProductFamilyHandle", "Maxio:ProductFamilyHandle")]
    [DataRow("Subdomain", "Maxio:Subdomain")]
    public void BlankRequiredSettingFailsNamingTheKey(string property, string key)
    {
        var settings = Valid();
        typeof(MaxioSettings).GetProperty(property)!.SetValue(settings, "  ");

        var result = new MaxioSettingsValidator().Validate(null, settings);

        Assert.IsTrue(result.Failed);
        StringAssert.Contains(result.FailureMessage, key);
    }

    [TestMethod]
    public void BaseUrlReplacesTheSubdomainRequirementButMustBeAbsolute()
    {
        var settings = Valid();
        settings.Subdomain = null;
        settings.BaseUrl = "https://proxy.example.com";
        Assert.IsTrue(new MaxioSettingsValidator().Validate(null, settings).Succeeded);

        settings.BaseUrl = "not a url";
        Assert.IsTrue(new MaxioSettingsValidator().Validate(null, settings).Failed);
    }

    [TestMethod]
    public void FailureMessagesNeverEchoTheSecret()
    {
        var settings = Valid();
        settings.ApiKey = "super-secret-value";
        settings.ProductFamilyHandle = "";

        var result = new MaxioSettingsValidator().Validate(null, settings);

        Assert.IsFalse(result.FailureMessage!.Contains("super-secret-value"));
    }

    [TestMethod]
    public void BaseUrlOverrideIsUsedVerbatimAndSubdomainFillsTheDerivedHost()
    {
        var withOverride = MaxioServiceCollectionExtensions.BuildClientOptions(
            new MaxioSettings { ApiKey = "k", Subdomain = "site", ProductFamilyHandle = "f", BaseUrl = "https://proxy.example.com/maxio" },
            NullLoggerFactory.Instance);
        Assert.AreEqual("https://proxy.example.com/maxio", withOverride.Server.Production.Us.BaseUrl);

        var derived = MaxioServiceCollectionExtensions.BuildClientOptions(
            new MaxioSettings { ApiKey = "k", Subdomain = "site", ProductFamilyHandle = "f" },
            NullLoggerFactory.Instance);
        Assert.AreEqual("site", derived.Server.Production.Us.Site);
        Assert.AreEqual("k", derived.BasicAuth!.Username);
        Assert.AreEqual("x", derived.BasicAuth.Password);
        Assert.IsFalse(derived.Logging.LogRequestBody);
        Assert.IsNotNull(derived.Logging.LoggerFactory);
    }

    [TestMethod]
    public void HostRefusesToStartWithoutAnApiKey()
    {
        using var app = new MaxioTestApplication();
        app.Settings["Maxio:ApiKey"] = "";

        var ex = Assert.ThrowsException<OptionsValidationException>(() => app.CreateClient());

        StringAssert.Contains(ex.Message, "Maxio:ApiKey");
    }

    [TestMethod]
    public async Task HostStartsWithValidSettings()
    {
        using var app = new MaxioTestApplication();

        var response = await app.CreateClient().GetAsync("swagger/v1/swagger.json");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "/api/subscription-plans");
    }
}

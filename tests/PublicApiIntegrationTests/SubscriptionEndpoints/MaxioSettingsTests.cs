using System;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MaxioSettingsTests
{
    private static MaxioSettings Valid() => new()
    {
        ApiKey = "key",
        Subdomain = "my-site",
        ProductFamilyHandle = "family",
    };

    [TestMethod]
    public void AcceptsCompleteSettings()
    {
        Assert.IsTrue(new MaxioSettingsValidator().Validate(null, Valid()).Succeeded);
    }

    [DataTestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("   ")]
    public void RejectsMissingOrBlankApiKeyWithoutEchoingValues(string? apiKey)
    {
        var settings = Valid();
        settings.ApiKey = apiKey;

        var result = new MaxioSettingsValidator().Validate(null, settings);

        Assert.IsTrue(result.Failed);
        StringAssert.Contains(result.FailureMessage, "Maxio:ApiKey");
    }

    [TestMethod]
    public void RejectsMissingProductFamilyAndSubdomain()
    {
        var result = new MaxioSettingsValidator().Validate(null, new MaxioSettings { ApiKey = "key" });

        Assert.IsTrue(result.Failed);
        StringAssert.Contains(result.FailureMessage, "Maxio:ProductFamilyHandle");
        StringAssert.Contains(result.FailureMessage, "Maxio:Subdomain");
    }

    [TestMethod]
    public void RejectsAHostNameAsSubdomain()
    {
        var settings = Valid();
        settings.Subdomain = "my-site.chargify.com";

        Assert.IsTrue(new MaxioSettingsValidator().Validate(null, settings).Failed);
    }

    [TestMethod]
    public void BaseUrlOverrideMakesSubdomainOptionalButMustBeAbsolute()
    {
        var settings = Valid();
        settings.Subdomain = null;
        settings.BaseUrl = "https://billing-proxy.example.com";
        Assert.IsTrue(new MaxioSettingsValidator().Validate(null, settings).Succeeded);

        settings.BaseUrl = "not a url";
        Assert.IsTrue(new MaxioSettingsValidator().Validate(null, settings).Failed);
    }

    [TestMethod]
    public void SubdomainSelectsTheSiteOnTheDefaultTemplate()
    {
        var options = MaxioBillingServiceCollectionExtensions.BuildClientOptions(Valid(), NullLoggerFactory.Instance, TimeProvider.System);

        Assert.AreEqual("my-site", options.Server.Production.Us.Site);
        Assert.AreEqual("https://{site}.chargify.com", options.Server.Production.Us.BaseUrl);
        Assert.AreEqual("key", options.BasicAuth!.Username);
        Assert.AreEqual("x", options.BasicAuth.Password);
        Assert.IsFalse(options.Logging.LogRequestBody);
        Assert.AreEqual(MaxioBillingServiceCollectionExtensions.PerAttemptTimeout, options.Timeout);
    }

    [TestMethod]
    public void BaseUrlOverrideIsUsedVerbatim()
    {
        var settings = Valid();
        settings.BaseUrl = "https://billing-proxy.example.com";

        var options = MaxioBillingServiceCollectionExtensions.BuildClientOptions(settings, NullLoggerFactory.Instance, TimeProvider.System);

        Assert.AreEqual("https://billing-proxy.example.com", options.Server.Production.Us.BaseUrl);
        Assert.AreEqual("https://billing-proxy.example.com", options.Server.Production.Eu.BaseUrl);
    }
}

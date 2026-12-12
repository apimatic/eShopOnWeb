using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MaxioSettingsTest
{
    private static MaxioSettings Valid() => new()
    {
        ApiKey = "key",
        Subdomain = "my-site",
        ProductFamilyHandle = "family",
    };

    [TestMethod]
    public void ValidSettingsPass()
    {
        Assert.IsTrue(new MaxioSettingsValidator().Validate(null, Valid()).Succeeded);
    }

    [DataTestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("   ")]
    public void BlankApiKeyFailsAndNamesTheKey(string? apiKey)
    {
        var settings = Valid();
        settings.ApiKey = apiKey!;

        var result = new MaxioSettingsValidator().Validate(null, settings);

        Assert.IsTrue(result.Failed);
        StringAssert.Contains(result.FailureMessage, "Maxio:ApiKey");
    }

    [TestMethod]
    public void MissingSubdomainAndFamilyFail()
    {
        var result = new MaxioSettingsValidator().Validate(null, new MaxioSettings { ApiKey = "key" });

        StringAssert.Contains(result.FailureMessage, "Maxio:Subdomain");
        StringAssert.Contains(result.FailureMessage, "Maxio:ProductFamilyHandle");
    }

    [TestMethod]
    public void SubdomainMustNotBeAUrl()
    {
        var settings = Valid();
        settings.Subdomain = "https://my-site.chargify.com";

        Assert.IsTrue(new MaxioSettingsValidator().Validate(null, settings).Failed);
    }

    [TestMethod]
    public void BaseUrlOverridesTheSubdomainVerbatim()
    {
        var settings = Valid();
        settings.Subdomain = "";
        settings.BaseUrl = "https://billing-proxy.example.com/maxio";

        Assert.IsTrue(new MaxioSettingsValidator().Validate(null, settings).Succeeded);
        var options = MaxioServiceCollectionExtensions.BuildClientOptions(settings, NullLoggerFactory.Instance, TimeProvider.System);
        Assert.AreEqual("https://billing-proxy.example.com/maxio", options.Server.Production.Us.BaseUrl);
    }

    [TestMethod]
    public void SubdomainFillsTheSiteAndCredentialsAreBasicAuthWithPasswordX()
    {
        var options = MaxioServiceCollectionExtensions.BuildClientOptions(Valid(), NullLoggerFactory.Instance, TimeProvider.System);

        Assert.AreEqual("my-site", options.Server.Production.Us.Site);
        Assert.AreEqual("https://{site}.chargify.com", options.Server.Production.Us.BaseUrl);
        Assert.AreEqual("key", options.BasicAuth!.Username);
        Assert.AreEqual("x", options.BasicAuth.Password);
        Assert.IsFalse(options.Logging.LogRequestBody);
        Assert.AreEqual(MaxioServiceCollectionExtensions.AttemptTimeout, options.Timeout);
    }

    [TestMethod]
    public void InsecureBaseUrlIsRejectedExceptOnLoopback()
    {
        var settings = Valid();
        settings.BaseUrl = "http://billing.example.com";
        Assert.IsTrue(new MaxioSettingsValidator().Validate(null, settings).Failed);

        settings.BaseUrl = "http://localhost:9999";
        Assert.IsTrue(new MaxioSettingsValidator().Validate(null, settings).Succeeded);
    }

    [TestMethod]
    public void EnvironmentVariablesOnlyFillKeysNothingElseSupplies()
    {
        var configured = new Dictionary<string, string?> { ["Maxio:ApiKey"] = "from-user-secrets" };
        var environment = new Dictionary<string, string?>
        {
            ["MAXIO_API_KEY"] = "from-env",
            ["MAXIO_SITE_SUBDOMAIN"] = "env-site",
            ["MAXIO_DEFAULT_PRODUCT_FAMILY"] = "env-family",
        };

        var fallbacks = MaxioSettings.EnvironmentFallbacks(k => configured.GetValueOrDefault(k), v => environment.GetValueOrDefault(v))
            .ToDictionary(kv => kv.Key, kv => kv.Value);

        Assert.IsFalse(fallbacks.ContainsKey("Maxio:ApiKey"));
        Assert.AreEqual("env-site", fallbacks["Maxio:Subdomain"]);
        Assert.AreEqual("env-family", fallbacks["Maxio:ProductFamilyHandle"]);
    }
}

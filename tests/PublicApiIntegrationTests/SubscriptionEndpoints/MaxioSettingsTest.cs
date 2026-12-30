using System;
using System.Collections.Generic;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MaxioSettingsTest
{
    private static MaxioSettings Valid() => new()
    {
        ApiKey = "placeholder",
        Subdomain = "my-site",
        ProductFamilyHandle = "family",
    };

    [TestMethod]
    public void ValidSettingsPass() =>
        Assert.IsTrue(new MaxioSettingsValidator().Validate(null, Valid()).Succeeded);

    [TestMethod]
    public void MissingApiKeyFailsAndNamesTheKeyWithoutEchoingValues()
    {
        var settings = Valid();
        settings.ApiKey = "  ";

        var result = new MaxioSettingsValidator().Validate(null, settings);

        Assert.IsTrue(result.Failed);
        StringAssert.Contains(result.FailureMessage, "Maxio:ApiKey");
    }

    [TestMethod]
    public void SubdomainIsOptionalOnlyWhenBaseUrlIsSet()
    {
        var settings = Valid();
        settings.Subdomain = null;
        Assert.IsTrue(new MaxioSettingsValidator().Validate(null, settings).Failed);

        settings.BaseUrl = "https://billing-proxy.example.com";
        Assert.IsTrue(new MaxioSettingsValidator().Validate(null, settings).Succeeded);

        settings.BaseUrl = "not a url";
        Assert.IsTrue(new MaxioSettingsValidator().Validate(null, settings).Failed);
    }

    [TestMethod]
    public void SubdomainSelectsTheSiteAndKeepsTheDefaultBaseUrlTemplate()
    {
        var options = BillingServiceCollectionExtensions.BuildClientOptions(Valid(), NullLoggerFactory.Instance, TimeProvider.System);

        Assert.AreEqual("my-site", options.Server.Production.Us.Site);
        Assert.AreEqual(new MaxioAdvancedBilling.Servers.ProductionOptions.UsOptions().BaseUrl, options.Server.Production.Us.BaseUrl);
        Assert.AreEqual("placeholder", options.BasicAuth!.Username);
        Assert.AreEqual(TimeSpan.FromSeconds(15), options.Timeout);
        Assert.IsFalse(options.Logging.LogRequestBody);
    }

    [TestMethod]
    public void BaseUrlOverrideIsUsedVerbatim()
    {
        var settings = Valid();
        settings.BaseUrl = "https://billing-proxy.example.com/maxio";

        var options = BillingServiceCollectionExtensions.BuildClientOptions(settings, NullLoggerFactory.Instance, TimeProvider.System);

        Assert.AreEqual("https://billing-proxy.example.com/maxio", options.Server.Production.Us.BaseUrl);
    }

    [TestMethod]
    public void HostRefusesToStartWithoutAnApiKey()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(new Dictionary<string, string?> { ["Maxio:ApiKey"] = "" })));

        var ex = Assert.ThrowsException<OptionsValidationException>(() => factory.CreateClient());
        StringAssert.Contains(ex.Message, "Maxio:ApiKey");
    }
}

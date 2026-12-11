using System;
using System.Collections.Generic;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MaxioConfigurationTest
{
    [TestMethod]
    public void HostRefusesToStart_WhenTheApiKeyIsBlank()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(new Dictionary<string, string?> { ["Maxio:ApiKey"] = "  " })));

        Exception? failure = null;
        try
        {
            factory.CreateClient();
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        Assert.IsNotNull(failure, "the host must not start without Maxio:ApiKey");
        StringAssert.Contains(failure!.ToString(), "Maxio:ApiKey is not configured");
    }

    [TestMethod]
    public void Validator_AcceptsSubdomainOrBaseUrl_AndRejectsMissingOrMalformedValues()
    {
        var validator = new MaxioSettingsValidator();

        Assert.IsTrue(validator.Validate(null, new MaxioSettings { ApiKey = "k", Subdomain = "site", ProductFamilyHandle = "f" }).Succeeded);
        Assert.IsTrue(validator.Validate(null, new MaxioSettings { ApiKey = "k", BaseUrl = "https://proxy.example.com", ProductFamilyHandle = "f" }).Succeeded);

        var missing = validator.Validate(null, new MaxioSettings());
        Assert.IsTrue(missing.Failed);
        StringAssert.Contains(missing.FailureMessage, "Maxio:ApiKey");
        StringAssert.Contains(missing.FailureMessage, "Maxio:ProductFamilyHandle");
        StringAssert.Contains(missing.FailureMessage, "Maxio:Subdomain");

        Assert.IsTrue(validator.Validate(null, new MaxioSettings { ApiKey = "k", BaseUrl = "not a url", ProductFamilyHandle = "f" }).Failed);
    }

    [TestMethod]
    public void ClientUsesBaseUrlVerbatim_OtherwiseTheSubdomain()
    {
        var withOverride = new MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions();
        MaxioServiceCollectionExtensions.ConfigureClient(withOverride,
            new MaxioSettings { ApiKey = "k", Subdomain = "ignored", BaseUrl = "https://proxy.example.com/maxio", ProductFamilyHandle = "f" });
        Assert.AreEqual("https://proxy.example.com/maxio", withOverride.Server.Production.Us.BaseUrl);

        var withSubdomain = new MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions();
        MaxioServiceCollectionExtensions.ConfigureClient(withSubdomain,
            new MaxioSettings { ApiKey = "k", Subdomain = "my-site", ProductFamilyHandle = "f" });
        Assert.AreEqual("my-site", withSubdomain.Server.Production.Us.Site);
        Assert.AreEqual("k", withSubdomain.BasicAuth!.Username);
        Assert.AreEqual("x", withSubdomain.BasicAuth.Password);
        Assert.IsFalse(withSubdomain.Logging.LogRequestBody);
    }
}

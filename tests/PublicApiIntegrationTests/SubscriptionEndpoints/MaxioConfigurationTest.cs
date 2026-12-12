using System;
using System.Linq;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MaxioConfigurationTest
{
    private static MaxioSettings Valid() => new()
    {
        ApiKey = "placeholder",
        Subdomain = "my-site",
        ProductFamilyHandle = "family",
    };

    [TestMethod]
    public void ValidSettingsPass() => Assert.AreEqual(0, MaxioSettingsValidator.Collect(Valid()).Count);

    [TestMethod]
    public void MissingOrBlankRequiredKeysAreNamedWithoutValues()
    {
        var failures = MaxioSettingsValidator.Collect(new MaxioSettings { ApiKey = "  ", Subdomain = null, ProductFamilyHandle = "" });

        Assert.IsTrue(failures.Any(f => f.StartsWith("Maxio:ApiKey")));
        Assert.IsTrue(failures.Any(f => f.StartsWith("Maxio:ProductFamilyHandle")));
        Assert.IsTrue(failures.Any(f => f.StartsWith("Maxio:Subdomain")));
    }

    [TestMethod]
    public void BaseUrlReplacesTheSubdomainRequirementAndMustBeLiteral()
    {
        var withBaseUrl = Valid();
        withBaseUrl.Subdomain = null;
        withBaseUrl.BaseUrl = "https://billing-proxy.example.com/maxio";
        Assert.AreEqual(0, MaxioSettingsValidator.Collect(withBaseUrl).Count);

        withBaseUrl.BaseUrl = "https://{site}.chargify.com";
        Assert.IsTrue(MaxioSettingsValidator.Collect(withBaseUrl).Any(f => f.StartsWith("Maxio:BaseUrl")));

        withBaseUrl.BaseUrl = "not a url";
        Assert.IsTrue(MaxioSettingsValidator.Collect(withBaseUrl).Any(f => f.StartsWith("Maxio:BaseUrl")));
    }

    [TestMethod]
    public void SubdomainMustNotBeAUrlAndEnvironmentMustBeKnown()
    {
        var s = Valid();
        s.Subdomain = "https://my-site.chargify.com";
        s.Environment = "APAC";
        var failures = MaxioSettingsValidator.Collect(s);
        Assert.IsTrue(failures.Any(f => f.StartsWith("Maxio:Subdomain")));
        Assert.IsTrue(failures.Any(f => f.StartsWith("Maxio:Environment")));
    }

    [TestMethod]
    public void SubdomainIsSubstitutedIntoTheSdkTemplate()
    {
        var options = new MaxioAdvancedBillingClientOptions();
        MaxioBillingRegistration.ApplyTo(options, Valid());

        Assert.AreEqual("my-site", options.Server.Production.Us.Site);
        Assert.AreEqual("my-site", options.Server.Production.Eu.Site);
        Assert.AreEqual("https://{site}.chargify.com", options.Server.Production.Us.BaseUrl);
        Assert.AreEqual(ServerEnvironment.Us, options.Environment);
        Assert.AreEqual("placeholder", options.BasicAuth!.Username);
        Assert.AreEqual("x", options.BasicAuth.Password);
        Assert.IsFalse(options.Logging.LogRequestBody);
        Assert.AreEqual(TimeSpan.FromSeconds(15), options.Timeout);
    }

    [TestMethod]
    public void BaseUrlOverrideIsUsedVerbatimForEveryEnvironment()
    {
        var s = Valid();
        s.BaseUrl = "https://billing-proxy.example.com/maxio";
        s.Environment = "eu";
        var options = new MaxioAdvancedBillingClientOptions();
        MaxioBillingRegistration.ApplyTo(options, s);

        Assert.AreEqual("https://billing-proxy.example.com/maxio", options.Server.Production.Us.BaseUrl);
        Assert.AreEqual("https://billing-proxy.example.com/maxio", options.Server.Production.Eu.BaseUrl);
        Assert.AreEqual(ServerEnvironment.Eu, options.Environment);
    }

    [TestMethod]
    public void CustomerReferenceIsStableCaseInsensitiveAndFreeOfPersonalData()
    {
        var a = MaxioSubscriptionBillingService.CustomerReference("DemoUser@Microsoft.com ");
        var b = MaxioSubscriptionBillingService.CustomerReference("demouser@microsoft.com");

        Assert.AreEqual(a, b);
        StringAssert.StartsWith(a, "eshop-");
        Assert.IsFalse(a.Contains("demouser"));
        Assert.AreNotEqual(a, MaxioSubscriptionBillingService.CustomerReference("admin@microsoft.com"));
    }
}

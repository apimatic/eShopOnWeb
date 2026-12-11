using System;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class MaxioSettingsTests
{
    [TestMethod]
    public void MissingApiKeyRefusesToStart()
    {
        var s = new MaxioSettings { Subdomain = "site" };
        Assert.ThrowsException<InvalidOperationException>(() => s.Validate());
    }

    [TestMethod]
    public void EnvironmentDefaultsToUsAndParsesEu()
    {
        Assert.AreEqual(ServerEnvironment.Us, new MaxioSettings().ResolveEnvironment());
        Assert.AreEqual(ServerEnvironment.Eu, new MaxioSettings { Environment = "eu" }.ResolveEnvironment());
    }

    [TestMethod]
    public void RelativeBaseUrlIsRejected()
    {
        var s = new MaxioSettings { ApiKey = "k", Subdomain = "s", BaseUrl = "not a url" };
        Assert.ThrowsException<InvalidOperationException>(() => s.Validate());
    }
}

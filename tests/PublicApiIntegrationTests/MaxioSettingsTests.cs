using System;
using System.Collections.Generic;
using MaxioAdvancedBilling;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class MaxioSettingsTests
{
    private static IConfiguration Config(params (string Key, string Value)[] values)
    {
        var dict = new Dictionary<string, string?>();
        foreach (var (k, v) in values) { dict[k] = v; }
        return new ConfigurationBuilder().AddInMemoryCollection(dict).Build();
    }

    [TestMethod]
    public void MissingApiKeyFailsFast()
    {
        Assert.ThrowsException<InvalidOperationException>(() =>
            MaxioSettings.Load(Config(("Maxio:Subdomain", "s"), ("Maxio:Environment", "US"))));
    }

    [TestMethod]
    public void BlankSubdomainFailsFastWithoutBaseUrl()
    {
        Assert.ThrowsException<InvalidOperationException>(() =>
            MaxioSettings.Load(Config(("Maxio:ApiKey", "k"), ("Maxio:Subdomain", " "))));
    }

    [TestMethod]
    public void BaseUrlOverrideIsUsedVerbatim()
    {
        var settings = MaxioSettings.Load(Config(("Maxio:ApiKey", "k"), ("Maxio:BaseUrl", "http://localhost:1234/x")));
        var options = new MaxioAdvancedBillingClientOptions();
        settings.Apply(options);
        Assert.AreEqual("http://localhost:1234/x", options.Server.Production.Us.BaseUrl);
    }

    [TestMethod]
    public void SubdomainIsUsedWhenNoBaseUrl()
    {
        var settings = MaxioSettings.Load(Config(("Maxio:ApiKey", "k"), ("Maxio:Subdomain", "mysite"), ("Maxio:Environment", "EU")));
        var options = new MaxioAdvancedBillingClientOptions();
        settings.Apply(options);
        Assert.AreEqual("mysite", options.Server.Production.Eu.Site);
    }
}

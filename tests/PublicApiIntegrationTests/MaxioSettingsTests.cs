using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class MaxioSettingsTests
{
    private static IConfiguration Config(params (string Key, string? Value)[] items)
    {
        var dict = new Dictionary<string, string?>();
        foreach (var (k, v) in items) dict[k] = v;
        return new ConfigurationBuilder().AddInMemoryCollection(dict).Build();
    }

    [TestMethod]
    public void Load_Throws_WhenApiKeyMissing()
    {
        var ex = Assert.ThrowsException<InvalidOperationException>(() => MaxioSettings.Load(
            Config(("Maxio:Subdomain", "s"), ("Maxio:ProductFamilyHandle", "f"))));
        StringAssert.Contains(ex.Message, "Maxio:ApiKey");
    }

    [TestMethod]
    public void Load_Throws_WhenFamilyBlank()
    {
        Assert.ThrowsException<InvalidOperationException>(() => MaxioSettings.Load(
            Config(("Maxio:ApiKey", "k"), ("Maxio:Subdomain", "s"), ("Maxio:ProductFamilyHandle", " "))));
    }

    [TestMethod]
    public void Load_Throws_WhenBaseUrlNotAbsolute()
    {
        Assert.ThrowsException<InvalidOperationException>(() => MaxioSettings.Load(
            Config(("Maxio:ApiKey", "k"), ("Maxio:Subdomain", "s"), ("Maxio:ProductFamilyHandle", "f"), ("Maxio:BaseUrl", "nope"))));
    }

    [TestMethod]
    public void Load_KeepsBaseUrlVerbatim()
    {
        var s = MaxioSettings.Load(Config(("Maxio:ApiKey", "k"), ("Maxio:Subdomain", "s"), ("Maxio:ProductFamilyHandle", "f"), ("Maxio:BaseUrl", "https://example.test/x")));
        Assert.AreEqual("https://example.test/x", s.BaseUrl);
    }
}

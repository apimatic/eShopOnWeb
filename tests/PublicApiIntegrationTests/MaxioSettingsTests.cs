using System;
using Microsoft.eShopWeb.PublicApi.BillingEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class MaxioSettingsTests
{
    private static MaxioSettings Valid() => new() { ApiKey = "k", Subdomain = "s", Environment = "us" };

    [TestMethod]
    public void ValidSettingsPass() => Valid().Validate();

    [DataTestMethod]
    [DataRow("ApiKey")]
    [DataRow("Subdomain")]
    [DataRow("Environment")]
    public void BlankSettingFailsStartupNamingTheKey(string key)
    {
        var s = Valid();
        typeof(MaxioSettings).GetProperty(key)!.SetValue(s, "  ");
        var ex = Assert.ThrowsException<InvalidOperationException>(s.Validate);
        StringAssert.Contains(ex.Message, $"Maxio:{key}");
    }

    [TestMethod]
    public void UnknownEnvironmentIsRefused()
    {
        var s = Valid();
        s.Environment = "mars";
        Assert.ThrowsException<InvalidOperationException>(s.Validate);
    }
}

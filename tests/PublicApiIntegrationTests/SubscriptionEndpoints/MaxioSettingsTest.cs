using System;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MaxioSettingsTest
{
    private static MaxioSettings Valid() => new() { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "f" };

    [TestMethod]
    public void ValidSettingsPass() => Valid().Validate();

    [TestMethod]
    public void BlankApiKeyRefusesToStartAndNamesTheKeyOnly()
    {
        var s = Valid();
        s.ApiKey = "  ";
        var ex = Assert.ThrowsException<InvalidOperationException>(() => s.Validate());
        StringAssert.Contains(ex.Message, "Maxio:ApiKey");
    }

    [TestMethod]
    public void BaseUrlCanReplaceSubdomain()
    {
        var s = Valid();
        s.Subdomain = null;
        s.BaseUrl = "https://example.test";
        s.Validate();
        s.BaseUrl = null;
        Assert.ThrowsException<InvalidOperationException>(() => s.Validate());
    }

    [TestMethod]
    public void MissingFamilyHandleIsRefused()
    {
        var s = Valid();
        s.ProductFamilyHandle = "";
        Assert.ThrowsException<InvalidOperationException>(() => s.Validate());
    }

    [TestMethod]
    public void UnknownCollectionMethodIsRefused()
    {
        var s = Valid();
        s.PaymentCollectionMethod = "bogus";
        Assert.ThrowsException<InvalidOperationException>(() => s.Validate());
    }
}

using System;
using Microsoft.eShopWeb.PublicApi.Payments;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.PaymentEndpoints;

[TestClass]
public class PayPalSettingsTest
{
    private static PayPalSettings Valid() => new() { ClientId = "id", ClientSecret = "secret", Environment = "sandbox", Currency = "USD" };

    [TestMethod]
    public void ValidSettingsPass() => Valid().Validate();

    [DataTestMethod]
    [DataRow("ClientId")]
    [DataRow("ClientSecret")]
    [DataRow("Currency")]
    public void BlankRequiredValueRefusesToStart(string key)
    {
        var s = Valid();
        typeof(PayPalSettings).GetProperty(key)!.SetValue(s, "  ");
        var ex = Assert.ThrowsException<InvalidOperationException>(s.Validate);
        StringAssert.Contains(ex.Message, $"PayPal:{key}");
    }

    [TestMethod]
    public void UnknownEnvironmentNeedsBaseUrl()
    {
        var s = Valid();
        s.Environment = "live";
        Assert.ThrowsException<InvalidOperationException>(s.Validate);
        s.BaseUrl = "https://example.test";
        s.Validate();
    }

    [TestMethod]
    public void BaseUrlMustBeAbsolute()
    {
        var s = Valid();
        s.BaseUrl = "not a url";
        Assert.ThrowsException<InvalidOperationException>(s.Validate);
    }

    [TestMethod]
    public void MoneyIsFormattedToTheCentWithInvariantCulture()
    {
        Assert.AreEqual("47.50", PayPalGateway.Format(47.5m));
        Assert.AreEqual("0.10", PayPalGateway.Format(0.1m));
    }
}

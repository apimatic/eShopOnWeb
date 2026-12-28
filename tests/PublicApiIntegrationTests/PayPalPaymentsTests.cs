using System;
using Microsoft.eShopWeb.PublicApi.Payments;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Microsoft.eShopWeb.PublicApiIntegrationTests;

[TestClass]
public class PayPalPaymentsTests
{
    private static CardInput Card(string number = "4111 1111 1111 1111", string expiry = "12/30") =>
        new(number, expiry, "123", "Test Shopper", new BillingAddressInput("us", "1 Main St", null, "San Jose", "CA", "95131"));

    [TestMethod]
    public void Amount_is_formatted_to_the_cent_and_never_rounded()
    {
        Assert.AreEqual("47.50", PayPalGateway.Format(47.5m));
        Assert.ThrowsException<PaymentException>(() => PayPalGateway.Format(10.005m));
        Assert.ThrowsException<PaymentException>(() => PayPalGateway.Format(0m));
    }

    [TestMethod]
    public void Card_is_normalised_without_keeping_formatting()
    {
        var c = CardValidation.Normalize(Card());
        Assert.AreEqual("4111111111111111", c.Number);
        Assert.AreEqual("2030-12", c.Expiry);
        Assert.AreEqual("US", c.BillingAddress.CountryCode);
    }

    [TestMethod]
    public void Bad_card_is_rejected_without_echoing_it()
    {
        var ex = Assert.ThrowsException<PaymentException>(() => CardValidation.Normalize(Card(number: "4111")));
        Assert.IsFalse(ex.Message.Contains("4111"));
    }

    [TestMethod]
    public void Customer_key_is_stable_and_fits_paypal_limits()
    {
        var k = PayPalGateway.CustomerKey("Demo@Microsoft.com");
        Assert.AreEqual(k, PayPalGateway.CustomerKey("demo@microsoft.com"));
        Assert.IsTrue(System.Text.RegularExpressions.Regex.IsMatch(k, "^[0-9a-zA-Z_-]{7,22}$"));
    }

    [TestMethod]
    [DataRow("", "secret", "PayPal:ClientId")]
    [DataRow("id", " ", "PayPal:ClientSecret")]
    public void Settings_refuse_blank_credentials(string id, string secret, string key)
    {
        var s = new PayPalSettings { ClientId = id, ClientSecret = secret, Currency = "USD" };
        var ex = Assert.ThrowsException<InvalidOperationException>(s.Validate);
        Assert.IsTrue(ex.Message.Contains(key));
    }

    [TestMethod]
    public void Live_without_base_url_is_refused_and_base_url_must_be_https()
    {
        var s = new PayPalSettings { ClientId = "a", ClientSecret = "b", Currency = "USD", Environment = "live" };
        Assert.ThrowsException<InvalidOperationException>(s.Validate);
        s.Environment = "sandbox";
        s.BaseUrl = "http://localhost:1";
        Assert.ThrowsException<InvalidOperationException>(s.Validate);
        s.BaseUrl = "https://example.test";
        s.Validate();
    }
}

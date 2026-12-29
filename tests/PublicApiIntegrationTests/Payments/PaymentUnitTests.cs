using System;
using Microsoft.eShopWeb.PublicApi.Payments;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Payments;

[TestClass]
public class PaymentUnitTests
{
    [TestMethod]
    [DataRow(39.0, "USD", "39.00")]
    [DataRow(8.5, "EUR", "8.50")]
    [DataRow(1200.0, "JPY", "1200")]
    public void FormatsAmountsToTheCurrencyMinorUnit(double amount, string currency, string expected) =>
        Assert.AreEqual(expected, MoneyFormat.Format((decimal)amount, currency));

    [TestMethod]
    public void RejectsAmountsFinerThanTheCurrencyAllows() =>
        Assert.ThrowsException<PaymentException>(() => MoneyFormat.Format(1.005m, "USD"));

    [TestMethod]
    public void SettingsRefuseMissingCredentialsWithoutEchoingValues()
    {
        var s = new PayPalSettings { ClientId = "id", ClientSecret = " ", Currency = "USD", Environment = "sandbox" };
        var ex = Assert.ThrowsException<InvalidOperationException>(s.Validate);
        StringAssert.Contains(ex.Message, "PayPal:ClientSecret");
    }

    [TestMethod]
    public void NonSandboxEnvironmentNeedsABaseUrl()
    {
        var s = new PayPalSettings { ClientId = "id", ClientSecret = "s", Currency = "USD", Environment = "live" };
        Assert.ThrowsException<InvalidOperationException>(s.Validate);
        s.BaseUrl = "https://api-m.paypal.com";
        s.Validate();
    }

    [TestMethod]
    public void CardInputNormalizesAndValidates()
    {
        var c = new CardInput { Number = "4111 1111 1111 1111", Expiry = "12/30", SecurityCode = "123" };
        var (number, expiry, _) = c.Validated();
        Assert.AreEqual("4111111111111111", number);
        Assert.AreEqual("2030-12", expiry);
        Assert.ThrowsException<PaymentException>(() => new CardInput { Number = "12", Expiry = "2030-12" }.Validated());
    }
}

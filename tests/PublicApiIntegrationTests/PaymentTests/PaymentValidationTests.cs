using System;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.PublicApi.Payments;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.PaymentTests;

[TestClass]
public class PaymentValidationTests
{
    [TestMethod]
    public void Expiry_is_normalised_to_year_month()
    {
        Assert.AreEqual("2030-12", CardInput.NormalizeExpiry("2030-12"));
        Assert.AreEqual("2030-12", CardInput.NormalizeExpiry("12/2030"));
        Assert.AreEqual("2030-12", CardInput.NormalizeExpiry("12/30"));
        Assert.ThrowsException<PaymentException>(() => CardInput.NormalizeExpiry("13/30"));
    }

    [TestMethod]
    public void Card_without_digits_is_rejected_and_never_printed()
    {
        var card = new CardInput { Number = "4111-1111-1111-1111", Expiry = "2030-12", SecurityCode = "123", Name = "A B" };
        Assert.AreEqual("2030-12", card.Validate());
        Assert.IsFalse(card.ToString()!.Contains("4111"));
        card.Number = "abcd";
        Assert.ThrowsException<PaymentException>(() => card.Validate());
    }

    [TestMethod]
    public void Settings_fail_fast_when_incomplete()
    {
        var ok = new PayPalSettings { ClientId = "a", ClientSecret = "b", Environment = "sandbox", Currency = "usd" };
        ok.Validate();
        Assert.AreEqual("USD", ok.Currency);

        Assert.ThrowsException<InvalidOperationException>(() => new PayPalSettings { ClientId = " ", ClientSecret = "b", Environment = "sandbox", Currency = "USD" }.Validate());
        Assert.ThrowsException<InvalidOperationException>(() => new PayPalSettings { ClientId = "a", ClientSecret = "b", Environment = "live", Currency = "USD" }.Validate());
        new PayPalSettings { ClientId = "a", ClientSecret = "b", Environment = "live", Currency = "USD", BaseUrl = "https://example.test" }.Validate();
        Assert.ThrowsException<InvalidOperationException>(() => new PayPalSettings { ClientId = "a", ClientSecret = "b", Environment = "sandbox", Currency = "JPY" }.Validate());
    }
}

using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.PublicApi.Payments;
using Microsoft.Extensions.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Payments;

[TestClass]
public class PayPalSettingsTests
{
    private static IConfiguration Config(params (string Key, string? Value)[] values)
    {
        var d = new Dictionary<string, string?>();
        foreach (var (k, v) in values) d["PayPal:" + k] = v;
        return new ConfigurationBuilder().AddInMemoryCollection(d).Build();
    }

    [TestMethod]
    public void AcceptsCompleteSandboxConfiguration()
    {
        var s = PayPalSettings.LoadAndValidate(Config(("ClientId", "id"), ("ClientSecret", "secret"), ("Environment", "Sandbox"), ("Currency", "usd")));
        Assert.AreEqual("USD", s.Currency);
        Assert.IsNull(s.BaseUrl);
    }

    [TestMethod]
    public void RefusesToStartWhenAPartOfTheCredentialIsBlank()
    {
        Assert.ThrowsException<InvalidOperationException>(() =>
            PayPalSettings.LoadAndValidate(Config(("ClientId", "id"), ("ClientSecret", "  "), ("Environment", "sandbox"), ("Currency", "USD"))));
        Assert.ThrowsException<InvalidOperationException>(() =>
            PayPalSettings.LoadAndValidate(Config(("ClientSecret", "s"), ("Environment", "sandbox"), ("Currency", "USD"))));
    }

    [TestMethod]
    public void RejectsBadCurrencyAndBadBaseUrl()
    {
        Assert.ThrowsException<InvalidOperationException>(() =>
            PayPalSettings.LoadAndValidate(Config(("ClientId", "i"), ("ClientSecret", "s"), ("Environment", "sandbox"), ("Currency", "JPY"))));
        Assert.ThrowsException<InvalidOperationException>(() =>
            PayPalSettings.LoadAndValidate(Config(("ClientId", "i"), ("ClientSecret", "s"), ("Environment", "sandbox"), ("Currency", "USD"), ("BaseUrl", "not a url"))));
    }

    [TestMethod]
    public void BaseUrlOverrideIsAcceptedForAnyEnvironmentName()
    {
        var s = PayPalSettings.LoadAndValidate(Config(("ClientId", "i"), ("ClientSecret", "s"), ("Environment", "other"), ("Currency", "EUR"), ("BaseUrl", "http://localhost:9999")));
        Assert.AreEqual("http://localhost:9999", s.BaseUrl);
    }

    [TestMethod]
    [DataRow(4750L, "47.50")]
    [DataRow(5L, "0.05")]
    [DataRow(100L, "1.00")]
    public void MoneyIsFormattedToTheCentWithoutFloatingPoint(long minor, string expected)
    {
        Assert.AreEqual(expected, PayPalGateway.Minor(minor));
        Assert.IsTrue(PayPalGateway.TryMinor(expected, out var back));
        Assert.AreEqual(minor, back);
    }

    [TestMethod]
    public void SubCentAmountsAreNotRepresentable() =>
        Assert.IsFalse(PayPalGateway.TryMinor("1.005", out _));

    [TestMethod]
    public void CardInputNeverPrintsItsFields() =>
        Assert.AreEqual("CardInput", new CardInput { Number = "4111111111111111", SecurityCode = "123" }.ToString());
}

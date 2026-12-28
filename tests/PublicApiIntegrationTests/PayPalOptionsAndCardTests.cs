using Microsoft.eShopWeb.PublicApi.Payments;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class PayPalOptionsAndCardTests
{
    private static PayPalOptions Valid() => new() { ClientId = "id", ClientSecret = "secret", Currency = "usd", Environment = "sandbox" };

    [TestMethod]
    public void ValidOptionsHaveNoProblems() => Assert.AreEqual(0, Valid().Validate().Count);

    [TestMethod]
    [DataRow(null, "s")]
    [DataRow("  ", "s")]
    [DataRow("id", "")]
    public void BlankCredentialsAreRejected(string? id, string? secret)
    {
        var o = Valid(); o.ClientId = id; o.ClientSecret = secret;
        Assert.IsTrue(o.Validate().Count > 0);
    }

    [TestMethod]
    public void NonSandboxEnvironmentNeedsBaseUrl()
    {
        var o = Valid(); o.Environment = "production";
        Assert.IsTrue(o.Validate().Count > 0);
        o.BaseUrl = "https://example.test";
        Assert.AreEqual(0, o.Validate().Count);
    }

    [TestMethod]
    public void CardExpiryIsNormalizedAndToStringIsRedacted()
    {
        var c = new CardDetails { Number = "4111 1111 1111 1111", Expiry = "12/2099", SecurityCode = "123" };
        var input = c.ToInput();
        Assert.AreEqual("2099-12", input.Expiry);
        Assert.AreEqual("4111111111111111", input.Number);
        Assert.IsFalse(c.ToString().Contains("4111"));
    }

    [TestMethod]
    [DataRow("123", "2099-12")]
    [DataRow("4111111111111111", "2001-01")]
    [DataRow("4111111111111111", "bad")]
    public void BadCardsAreRejectedWithoutEchoingValues(string number, string expiry)
    {
        var c = new CardDetails { Number = number, Expiry = expiry, SecurityCode = "123" };
        var ex = Assert.ThrowsException<PaymentRuleException>(() => c.ToInput());
        Assert.AreEqual(400, ex.StatusCode);
        Assert.IsFalse(ex.Message.Contains(number));
    }

    [TestMethod]
    public void MoneyIsFormattedToTheCent()
    {
        Assert.AreEqual("47.50", PayPalGateway.MoneyValue(47.5m));
        Assert.AreEqual("0.01", PayPalGateway.MoneyValue(0.005m));
    }
}

using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.PayPal;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.PayPal;

[TestClass]
public class PayPalSupportTests
{
    private static PayPalSettings Valid() => new() { ClientId = "id", ClientSecret = "secret", Environment = "Sandbox", Currency = "USD" };

    [TestMethod]
    public void ValidSettingsPass() => Assert.AreEqual(0, PayPalSettings.Validate(Valid()).Length);

    [TestMethod]
    public void BlankCredentialPartsAreRejectedByKeyName()
    {
        var s = Valid(); s.ClientSecret = "  ";
        var errors = PayPalSettings.Validate(s);
        Assert.AreEqual(1, errors.Length);
        StringAssert.Contains(errors[0], "PayPal:ClientSecret");
    }

    [TestMethod]
    public void NonSandboxEnvironmentNeedsBaseUrl()
    {
        var s = Valid(); s.Environment = "Live";
        Assert.AreEqual(1, PayPalSettings.Validate(s).Length);
        s.BaseUrl = "https://example.test";
        Assert.AreEqual(0, PayPalSettings.Validate(s).Length);
    }

    [TestMethod]
    public void ZeroDecimalCurrencyIsRejected()
    {
        var s = Valid(); s.Currency = "JPY";
        Assert.AreEqual(1, PayPalSettings.Validate(s).Length);
    }

    [TestMethod]
    [DataRow("2030-12", "2030-12")]
    [DataRow("12/30", "2030-12")]
    [DataRow("1/2031", "2031-01")]
    public void ExpiryFormatsAreNormalised(string input, string expected)
    {
        var c = new CardPayload { Number = "4111 1111 1111 1111", Expiry = input, SecurityCode = "123" }.ToPayableCard();
        Assert.AreEqual(expected, c.Expiry);
        Assert.AreEqual("4111111111111111", c.Number);
    }

    [TestMethod]
    public void CardPayloadNeverPrintsItsFields()
    {
        var text = new CardPayload { Number = "4111111111111111", SecurityCode = "123" }.ToString();
        Assert.IsFalse(text.Contains("4111"));
    }

    [TestMethod]
    public void OneOffCardRequiresSecurityCode()
    {
        Assert.ThrowsException<PaymentException>(() => new CardPayload { Number = "4111111111111111", Expiry = "2030-12" }.ToPayableCard());
    }

    [TestMethod]
    public void MoneyIsFormattedToTheCent() => Assert.AreEqual("47.50", PayPalGateway.FormatMoney(47.5m));

    [TestMethod]
    public async Task PaymentEndpointsRequireAuthentication()
    {
        var client = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-orders")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/payment-methods")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsync("api/orders/1/fulfil", null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/reconciliation?from=2026-01-01T00:00:00Z&to=2026-01-02T00:00:00Z")).StatusCode);
    }
}

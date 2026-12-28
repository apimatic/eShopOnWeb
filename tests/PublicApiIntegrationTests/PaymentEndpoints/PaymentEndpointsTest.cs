using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Payments;
using Microsoft.Extensions.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.PaymentEndpoints;

[TestClass]
public class PaymentEndpointsTest
{
    [TestMethod]
    [DataRow("POST", "/api/orders")]
    [DataRow("GET", "/api/my-orders")]
    [DataRow("POST", "/api/orders/1/pay")]
    [DataRow("POST", "/api/orders/1/fulfil")]
    [DataRow("POST", "/api/orders/1/cancel")]
    [DataRow("POST", "/api/orders/1/refunds")]
    [DataRow("GET", "/api/reconciliation?from=2026-01-01T00:00:00Z&to=2026-01-02T00:00:00Z")]
    [DataRow("POST", "/api/payment-methods")]
    [DataRow("GET", "/api/payment-methods")]
    [DataRow("DELETE", "/api/payment-methods/abc")]
    public async Task RequiresAuthentication(string method, string url)
    {
        var client = ProgramTest.NewClient;
        var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), url));
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task OperatorEndpointsRejectShoppers()
    {
        var client = ProgramTest.NewClient;
        var login = await client.PostAsJsonAsync("api/authenticate", new { username = "demouser@microsoft.com", password = "Pass@word1" });
        var token = (await login.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>()).GetProperty("token").GetString();
        foreach (var (method, url) in new[] { ("POST", "/api/orders/1/fulfil"), ("POST", "/api/orders/1/cancel"), ("GET", "/api/reconciliation?from=2026-01-01T00:00:00Z&to=2026-01-02T00:00:00Z") })
        {
            var req = new HttpRequestMessage(new HttpMethod(method), url);
            req.Headers.Authorization = new("Bearer", token);
            Assert.AreEqual(HttpStatusCode.Forbidden, (await client.SendAsync(req)).StatusCode, url);
        }
    }

    [TestMethod]
    public void CardInputNormalizesAndNeverEchoesValues()
    {
        var card = new CardInput { Number = "4111 1111 1111 1111", Expiry = "12/45", SecurityCode = "123" };
        var (number, expiry) = card.Normalize();
        Assert.AreEqual("4111111111111111", number);
        Assert.AreEqual("2045-12", expiry);

        var bad = new CardInput { Number = "4111111111111111", Expiry = "2001-01", SecurityCode = "123" };
        var ex = Assert.ThrowsException<PaymentException>(() => bad.Normalize());
        Assert.IsFalse(ex.Message.Contains("4111"));
        Assert.IsFalse(card.ToString()!.Contains("4111"));
    }

    [TestMethod]
    public void SettingsRefuseMissingValues()
    {
        static IConfiguration Config(params (string, string?)[] kv) =>
            new ConfigurationBuilder().AddInMemoryCollection(Array.ConvertAll(kv, x => new System.Collections.Generic.KeyValuePair<string, string?>(x.Item1, x.Item2))).Build();

        var ex = Assert.ThrowsException<InvalidOperationException>(() => PayPalSettings.Load(Config(
            ("PayPal:ClientId", "id"), ("PayPal:ClientSecret", " "), ("PayPal:Environment", "sandbox"), ("PayPal:Currency", "USD"))));
        StringAssert.Contains(ex.Message, "PayPal:ClientSecret");

        var ok = PayPalSettings.Load(Config(("PayPal:ClientId", "id"), ("PayPal:ClientSecret", "s"), ("PayPal:Environment", "sandbox"), ("PayPal:Currency", "usd")));
        Assert.AreEqual("USD", ok.Currency);
        Assert.IsNull(ok.BaseUrl);

        // A base URL override makes the environment irrelevant.
        var custom = PayPalSettings.Load(Config(("PayPal:ClientId", "id"), ("PayPal:ClientSecret", "s"), ("PayPal:Environment", "live"), ("PayPal:Currency", "USD"), ("PayPal:BaseUrl", "https://example.test")));
        Assert.AreEqual("https://example.test", custom.BaseUrl);
        Assert.ThrowsException<InvalidOperationException>(() => PayPalSettings.Load(Config(
            ("PayPal:ClientId", "id"), ("PayPal:ClientSecret", "s"), ("PayPal:Environment", "live"), ("PayPal:Currency", "USD"))));
    }
}

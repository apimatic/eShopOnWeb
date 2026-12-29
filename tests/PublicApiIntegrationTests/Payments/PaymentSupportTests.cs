using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Payments;
using Microsoft.Extensions.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Payments;

[TestClass]
public class PaymentSupportTests
{
    private static IConfiguration Config(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    [TestMethod]
    public void Options_bind_from_the_PayPal_section()
    {
        var o = PayPalOptions.Load(Config(new()
        {
            ["PayPal:ClientId"] = "id", ["PayPal:ClientSecret"] = "secret", ["PayPal:Environment"] = "Sandbox",
            ["PayPal:Currency"] = "eur", ["PayPal:BaseUrl"] = "http://localhost:9999"
        }));
        Assert.AreEqual("EUR", o.Currency);
        Assert.AreEqual("http://localhost:9999", o.BaseUrl);
    }

    [TestMethod]
    public void Options_refuse_a_blank_secret()
    {
        Environment.SetEnvironmentVariable("PAYPAL_CLIENT_SECRET", null);
        Assert.ThrowsException<InvalidOperationException>(() => PayPalOptions.Load(Config(new()
        {
            ["PayPal:ClientId"] = "id", ["PayPal:ClientSecret"] = " ", ["PayPal:Environment"] = "sandbox", ["PayPal:Currency"] = "USD"
        })));
    }

    [TestMethod]
    public void Money_is_formatted_to_the_cent_regardless_of_culture()
    {
        Assert.AreEqual("47.50", PayPalGateway.Format(47.5m));
        Assert.AreEqual(12.00m, PayPalGateway.Parse("12.00"));
    }

    [DataTestMethod]
    [DataRow("2030-12", "2030-12")]
    [DataRow("12/30", "2030-12")]
    [DataRow("1/2031", "2031-01")]
    public void Expiry_is_normalised(string input, string expected) =>
        Assert.AreEqual(expected, PaymentService.NormalizeExpiry(input));

    [TestMethod]
    public async Task Converge_writes_once_and_a_repeat_finds_the_record()
    {
        var converge = new Converge();
        string? stored = null;
        var writes = 0;
        Task<string?> Find() => Task.FromResult(stored);
        async Task<string> Write() { writes++; await Task.Delay(50); return stored = "done"; }
        await Task.WhenAll(converge.Once("k", Find, Write), converge.Once("k", Find, Write), converge.Once("k", Find, Write));
        Assert.AreEqual(1, writes);
    }

    [TestMethod]
    public async Task Converge_answers_with_the_record_when_a_dropped_write_actually_landed()
    {
        var converge = new Converge();
        string? stored = null;
        var result = await converge.Once("k2", () => Task.FromResult(stored), () =>
        {
            stored = "landed";
            throw new PayPalException("op", null, null, null, null, "dropped", unknownOutcome: true);
        });
        Assert.AreEqual("landed", result);
    }
}

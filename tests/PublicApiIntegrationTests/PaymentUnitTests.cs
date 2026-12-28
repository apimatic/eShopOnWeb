using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Payments;
using Microsoft.Extensions.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class PaymentUnitTests
{
    [TestMethod]
    public void CardInput_NormalizesExpiryAndNeverPrintsDetails()
    {
        var card = new CardInput { Number = "4111 1111 1111 1111", Expiry = "12/30", SecurityCode = "123" };
        Assert.AreEqual("4111111111111111", card.CleanNumber);
        Assert.AreEqual("2030-12", card.NormalizedExpiry);
        Assert.IsFalse(card.ToString().Contains("4111"));
    }

    [TestMethod]
    public void CardInput_RejectsBadNumber()
    {
        var card = new CardInput { Number = "12", Expiry = "2030-12" };
        Assert.ThrowsException<PaymentException>(() => card.Validate());
    }

    [TestMethod]
    public async Task Converge_WritesOnceForConcurrentCallersOfOneKey()
    {
        var converge = new Converge();
        string? stored = null;
        var writes = 0;
        Task<string> Call() => converge.Once("k",
            _ => Task.FromResult(stored),
            async () => { writes++; await Task.Delay(50); stored = "done"; return stored; });

        var results = await Task.WhenAll(Call(), Call(), Call());
        Assert.AreEqual(1, writes);
        CollectionAssert.AreEqual(new[] { "done", "done", "done" }, results);
    }

    [TestMethod]
    public async Task Converge_ReturnsWhatLandedAfterAFailedWrite()
    {
        var converge = new Converge();
        string? stored = null;
        var result = await converge.Once("k2",
            afterFailure => Task.FromResult(afterFailure ? "landed" : stored),
            () => throw new PaymentException(504, "timeout", unknownOutcome: true));
        Assert.AreEqual("landed", result);
    }

    [TestMethod]
    public void PayPalOptions_FailsFastNamingTheMissingKeyOnly()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["PayPal:ClientId"] = "id-placeholder", ["PayPal:Environment"] = "Sandbox", ["PayPal:Currency"] = "USD"
        }).Build();
        var options = PayPalOptions.Load(config);
        options.ClientSecret = "";
        var ex = Assert.ThrowsException<InvalidOperationException>(() => options.Validate());
        StringAssert.Contains(ex.Message, "PayPal:ClientSecret");
        Assert.IsFalse(ex.Message.Contains("id-placeholder"));
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Payments;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class PaymentSupportTests
{
    [TestMethod]
    public async Task KeyedLock_SerializesOneKey_AndForgetsKeysWhenDone()
    {
        var locks = new KeyedLock();
        var running = 0; var maxRunning = 0;
        async Task<int> Work()
        {
            var n = Interlocked.Increment(ref running);
            maxRunning = Math.Max(maxRunning, n);
            await Task.Delay(10);
            Interlocked.Decrement(ref running);
            return n;
        }

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => locks.RunAsync("order:1", Work)));

        Assert.AreEqual(1, maxRunning);
        Assert.AreEqual(0, locks.ActiveKeys);
    }

    [TestMethod]
    public async Task Converge_AnswersWithWhatLanded_WhenAWriteOutcomeIsUnknown()
    {
        var landed = false;
        var result = await Converge.OnceAsync<string>(
            find: () => Task.FromResult(landed ? "held-by-provider" : null),
            write: () => { landed = true; throw new PaymentException(502, "provider_unreachable", "dropped", outcomeUnknown: true); });
        Assert.AreEqual("held-by-provider", result);
    }

    [TestMethod]
    public async Task Converge_KeepsTheError_WhenNothingLanded()
    {
        await Assert.ThrowsExceptionAsync<PaymentException>(() => Converge.OnceAsync<string>(
            find: () => Task.FromResult<string?>(null),
            write: () => throw new PaymentException(422, "declined", "no", providerRefusal: true)));
    }

    [TestMethod]
    public async Task Converge_DoesNotWrite_WhenTheRecordExists()
    {
        var wrote = false;
        var result = await Converge.OnceAsync<string>(find: () => Task.FromResult<string?>("exists"), write: () => { wrote = true; return Task.FromResult("new"); });
        Assert.AreEqual("exists", result);
        Assert.IsFalse(wrote);
    }

    [TestMethod]
    [DataRow(null, "secret", "USD", null)]
    [DataRow("id", " ", "USD", null)]
    [DataRow("id", "secret", "US", null)]
    [DataRow("id", "secret", "USD", "not a url")]
    public void Settings_RefuseToValidate_WhenAPartIsMissingOrBlank(string? id, string? secret, string? currency, string? baseUrl)
    {
        var s = new PayPalSettings { ClientId = id, ClientSecret = secret, Currency = currency, BaseUrl = baseUrl, Environment = "sandbox" };
        Assert.ThrowsException<InvalidOperationException>(s.Validate);
    }

    [TestMethod]
    public void Settings_RequireBaseUrl_ForNonSandbox()
    {
        var s = new PayPalSettings { ClientId = "id", ClientSecret = "s", Currency = "USD", Environment = "live" };
        Assert.ThrowsException<InvalidOperationException>(s.Validate);
        s.BaseUrl = "https://example.test";
        s.Validate();
    }

    [TestMethod]
    [DataRow(47.5, "47.50")]
    [DataRow(0.1, "0.10")]
    [DataRow(1234.567, "1234.57")]
    public void Money_IsFormattedToTheCent_InvariantCulture(double amount, string expected) =>
        Assert.AreEqual(expected, PayPalGateway.FormatMoney((decimal)amount));
}

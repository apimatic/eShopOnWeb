using System.Linq;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Payments;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Payments;

[TestClass]
public class PayPalSettingsTests
{
    private static PayPalSettings Valid() => new() { ClientId = "id", ClientSecret = "secret", Currency = "usd", Environment = "sandbox" };

    [TestMethod]
    public void ValidSettingsHaveNoErrors() => Assert.AreEqual(0, Valid().Validate().Count);

    [TestMethod]
    [DataRow("ClientId")]
    [DataRow("ClientSecret")]
    public void BlankCredentialPartIsRejectedByName(string part)
    {
        var s = Valid();
        if (part == "ClientId") s.ClientId = " "; else s.ClientSecret = null;
        Assert.IsTrue(s.Validate().Any(e => e.Contains($"PayPal:{part}")));
    }

    [TestMethod]
    public void CurrencyMustBeThreeLettersAndTwoDecimal()
    {
        var s = Valid(); s.Currency = "US";
        Assert.IsTrue(s.Validate().Count > 0);
        s.Currency = "JPY";
        Assert.IsTrue(s.Validate().Count > 0);
    }

    [TestMethod]
    public void BaseUrlMustBeAbsolute()
    {
        var s = Valid(); s.BaseUrl = "not a url";
        Assert.IsTrue(s.Validate().Any(e => e.Contains("PayPal:BaseUrl")));
        s.BaseUrl = "https://example.test";
        Assert.AreEqual(0, s.Validate().Count);
    }

    [TestMethod]
    public void AmountsAreFormattedToTheCentWithInvariantCulture()
    {
        Assert.AreEqual("39.00", PayPalGateway.Fmt(39m));
        Assert.AreEqual("8.50", PayPalGateway.Fmt(8.5m));
    }

    [TestMethod]
    public async Task TurnsRunSameKeyWorkOneAtATime()
    {
        var turns = new Turns();
        var running = 0; var max = 0;
        async Task<int> Work()
        {
            var now = System.Threading.Interlocked.Increment(ref running);
            max = System.Math.Max(max, now);
            await Task.Delay(20);
            System.Threading.Interlocked.Decrement(ref running);
            return 1;
        }
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => turns.Take("order:1", Work, default)));
        Assert.AreEqual(1, max);
    }
}

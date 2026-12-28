using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Payments;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Payments;

[TestClass]
public class PaymentPrimitivesTests
{
    [TestMethod]
    [DataRow(47.5, "USD", "47.50", 4750)]
    [DataRow(0.005, "USD", "0.01", 1)]
    [DataRow(1200, "JPY", "1200", 1200)]
    public void Money_formats_and_converts_to_minor_units(double value, string currency, string wire, long minor)
    {
        Assert.AreEqual(wire, Money.ToWire((decimal)value, currency));
        Assert.AreEqual(minor, Money.ToMinor((decimal)value, currency));
    }

    [TestMethod]
    public void Settings_refuse_blank_credentials_without_echoing_values()
    {
        var s = new PayPalSettings { ClientId = " ", ClientSecret = "", Currency = "USD", Environment = "sandbox" };
        var ex = Assert.ThrowsException<InvalidOperationException>(s.Validate);
        StringAssert.Contains(ex.Message, "PayPal:ClientId");
        StringAssert.Contains(ex.Message, "PayPal:ClientSecret");
    }

    [TestMethod]
    public void Settings_reject_unknown_environment_and_bad_base_url()
    {
        var s = new PayPalSettings { ClientId = "a", ClientSecret = "b", Currency = "usd", Environment = "live", BaseUrl = "not a url" };
        var ex = Assert.ThrowsException<InvalidOperationException>(s.Validate);
        StringAssert.Contains(ex.Message, "PayPal:Environment");
        StringAssert.Contains(ex.Message, "PayPal:BaseUrl");
    }

    [TestMethod]
    public void Settings_accept_a_complete_configuration()
    {
        var s = new PayPalSettings { ClientId = "a", ClientSecret = "b", Currency = "usd", Environment = "Sandbox", BaseUrl = "http://localhost:1" };
        s.Validate();
        Assert.AreEqual("USD", s.Currency);
    }

    [TestMethod]
    public async Task KeyedLocks_serialize_one_key_and_run_other_keys_in_parallel()
    {
        var locks = new KeyedLocks();
        var running = 0; var max = 0;
        async Task Work(string key)
        {
            using var _ = await locks.AcquireAsync(key);
            var now = System.Threading.Interlocked.Increment(ref running);
            max = Math.Max(max, now);
            await Task.Delay(30);
            System.Threading.Interlocked.Decrement(ref running);
        }
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Work("same")));
        Assert.AreEqual(1, max);
        max = 0;
        await Task.WhenAll(Work("a"), Work("b"));
        Assert.AreEqual(2, max);
    }

    [TestMethod]
    public void Card_input_never_prints_the_card()
    {
        var c = new CardInput { Number = "4111111111111111", SecurityCode = "123" };
        Assert.IsFalse(c.ToString().Contains("4111"));
    }
}

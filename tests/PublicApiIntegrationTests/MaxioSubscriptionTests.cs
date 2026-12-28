using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class MaxioSubscriptionTests
{
    [TestMethod]
    public async Task Converge_ConcurrentCallersOfOneKey_WriteOnce()
    {
        var converge = new Converge();
        string? stored = null;
        var writes = 0;

        Task<string> Call() => converge.Once("k",
            _ => Task.FromResult(stored),
            async _ => { await Task.Delay(50); Interlocked.Increment(ref writes); stored = "done"; return stored; },
            CancellationToken.None);

        var results = await Task.WhenAll(Call(), Call(), Call());

        Assert.AreEqual(1, writes);
        Assert.IsTrue(results.All(r => r == "done"));
    }

    [TestMethod]
    [DataRow(null, "s", "f")]
    [DataRow("k", " ", "f")]
    [DataRow("k", "s", "")]
    public void Settings_MissingRequiredKey_FailsFast(string? key, string sub, string family)
    {
        var settings = new MaxioSettings { ApiKey = key, Subdomain = sub, ProductFamilyHandle = family };
        var ex = Assert.ThrowsException<InvalidOperationException>(settings.EnsureValid);
        StringAssert.StartsWith(ex.Message, "Maxio:");
    }

    [TestMethod]
    public void Settings_BadBaseUrl_Rejected()
    {
        var settings = new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "f", BaseUrl = "not a url" };
        Assert.ThrowsException<InvalidOperationException>(settings.EnsureValid);
    }

    [TestMethod]
    public void CustomerReference_IsStableAndCaseInsensitive() =>
        Assert.AreEqual(SubscriptionService.CustomerReference("A@b.com"), SubscriptionService.CustomerReference(" a@b.com"));
}

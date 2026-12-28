using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Subscriptions;

[TestClass]
public class SubscriptionSupportTests
{
    [TestMethod]
    public async Task ConcurrentCallersOfOneKeyWriteOnce()
    {
        var converge = new Converge();
        string? stored = null;
        var writes = 0;
        Task<string> Call() => converge.Once("k",
            _ => Task.FromResult(stored),
            async _ => { Interlocked.Increment(ref writes); await Task.Delay(50); return stored = "done"; },
            CancellationToken.None);

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Call()));

        Assert.AreEqual(1, writes);
        Assert.IsTrue(results.All(r => r == "done"));
    }

    [TestMethod]
    public void SettingsRequireKeyFamilyAndSubdomainOrBaseUrl()
    {
        var v = new MaxioSettingsValidator();
        Assert.IsTrue(v.Validate(null, new MaxioSettings()).Failed);
        Assert.IsTrue(v.Validate(null, new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f" }).Failed);
        Assert.IsTrue(v.Validate(null, new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f", Subdomain = "s" }).Succeeded);
        Assert.IsTrue(v.Validate(null, new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f", BaseUrl = "https://h.example" }).Succeeded);
        Assert.IsTrue(v.Validate(null, new MaxioSettings { ApiKey = " ", ProductFamilyHandle = "f", Subdomain = "s" }).Failed);
    }
}

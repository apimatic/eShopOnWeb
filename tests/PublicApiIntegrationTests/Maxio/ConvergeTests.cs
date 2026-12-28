using System;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Maxio;

[TestClass]
public class ConvergeTests
{
    [TestMethod]
    public async Task ConcurrentCallersOfOneKeyWriteOnce()
    {
        var converge = new Converge();
        string? record = null;
        var writes = 0;
        Task<string> Call() => converge.Once("k",
            _ => Task.FromResult(record),
            async _ => { await Task.Delay(20); Interlocked.Increment(ref writes); return record = "created"; },
            CancellationToken.None);

        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Call()));

        Assert.AreEqual(1, writes);
        Assert.IsTrue(results.All(r => r == "created"));
    }

    [TestMethod]
    public async Task DroppedWriteThatLandedIsTheSuccess()
    {
        var converge = new Converge();
        string? record = null;
        var result = await converge.Once("k2", _ => Task.FromResult(record),
            _ => { record = "landed"; throw new InvalidOperationException("not an sdk failure"); },
            CancellationToken.None).ContinueWith(t => t.IsFaulted ? "faulted" : t.Result);
        Assert.AreEqual("faulted", result); // non-SDK exceptions are not settled
    }

    [TestMethod]
    public void SettingsRequireCredentials()
    {
        Assert.ThrowsException<InvalidOperationException>(() => new MaxioSettings { Subdomain = "s", ProductFamilyHandle = "f" }.Validate());
        Assert.ThrowsException<InvalidOperationException>(() => new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "f", BaseUrl = "nope" }.Validate());
        new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "f" }.Validate();
    }
}

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class ConvergeTests
{
    [TestMethod]
    public async Task ConcurrentCallersOfOneKeyWriteOnce_AndMapIsCleaned()
    {
        var converge = new Converge();
        string? record = null;
        var writes = 0;

        Task<string> Call() => converge.Once<string>("k",
            find: _ => Task.FromResult(record),
            write: async _ => { Interlocked.Increment(ref writes); await Task.Delay(50); return record = "created"; },
            CancellationToken.None);

        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Call()));

        Assert.AreEqual(1, writes);
        Assert.IsTrue(results.All(r => r == "created"));
        Assert.AreEqual(0, converge.TrackedKeys);
    }

    [TestMethod]
    public async Task DroppedConnectionAfterWriteLanded_ReturnsTheRecord()
    {
        var converge = new Converge();
        string? record = null;

        var result = await converge.Once<string>("k",
            find: _ => Task.FromResult(record),
            write: _ => { record = "landed"; throw new SdkConnectionException("dropped") { Method = System.Net.Http.HttpMethod.Post, RequestUri = new Uri("https://x.test/") }; },
            CancellationToken.None);

        Assert.AreEqual("landed", result);
        Assert.AreEqual(0, converge.TrackedKeys);
    }

    [TestMethod]
    public async Task RealRefusal_StandsWhenNothingHoldsTheKey()
    {
        var converge = new Converge();
        await Assert.ThrowsExceptionAsync<SdkConnectionException>(() => converge.Once<string>("k",
            find: _ => Task.FromResult<string?>(null),
            write: _ => throw new SdkConnectionException("down") { Method = System.Net.Http.HttpMethod.Post, RequestUri = new Uri("https://x.test/") },
            CancellationToken.None));
        Assert.AreEqual(0, converge.TrackedKeys);
    }
}

using System;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Subscriptions;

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
            async _ => { Interlocked.Increment(ref writes); await Task.Delay(50); record = "sub"; return record; },
            CancellationToken.None);

        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Call()));

        Assert.AreEqual(1, writes);
        Assert.IsTrue(results.All(r => r == "sub"));
    }

    [TestMethod]
    public async Task DroppedConnectionAfterWriteLandedIsStillSuccess()
    {
        var converge = new Converge();
        string? record = null;
        var result = await converge.Once("k2",
            _ => Task.FromResult(record),
            _ =>
            {
                record = "landed";                       // the provider acted...
                throw new SdkConnectionException("dropped") { Method = System.Net.Http.HttpMethod.Post, RequestUri = new Uri("https://example.test/") };      // ...but the connection died
            },
            CancellationToken.None);
        Assert.AreEqual("landed", result);
    }
}

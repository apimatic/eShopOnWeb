using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class ConvergeTests
{
    [TestMethod]
    public async Task ConcurrentCallersOfOneKeyWriteOnce()
    {
        var converge = new Converge();
        string? record = null;
        int writes = 0;

        Task<string> Call() => converge.Once<string>("k",
            _ => Task.FromResult(record),
            async _ => { await Task.Delay(50); Interlocked.Increment(ref writes); return record = "made"; },
            CancellationToken.None);

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Call()));

        Assert.AreEqual(1, writes);
        Assert.IsTrue(results.All(r => r == "made"));
    }

    [TestMethod]
    public async Task ExistingRecordIsTheSuccessAndNothingIsWritten()
    {
        var converge = new Converge();
        var r = await converge.Once<string>("k", _ => Task.FromResult<string?>("there"),
            _ => throw new InvalidOperationException("must not write"), CancellationToken.None);
        Assert.AreEqual("there", r);
    }

    [TestMethod]
    public async Task NonProviderFailureIsNotSwallowed()
    {
        var converge = new Converge();
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => converge.Once<string>("k",
            _ => Task.FromResult<string?>(null),
            _ => throw new InvalidOperationException("boom"), CancellationToken.None));
    }
}

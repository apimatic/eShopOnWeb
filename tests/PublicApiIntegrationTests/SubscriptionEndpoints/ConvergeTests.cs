using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class ConvergeTests
{
    [TestMethod]
    public async Task ConcurrentCallersOfOneKeyWriteOnce()
    {
        var converge = new Converge();
        string? stored = null;
        var writes = 0;

        Task<string?> Find(CancellationToken _) => Task.FromResult(stored);
        async Task<string> Write(CancellationToken _)
        {
            Interlocked.Increment(ref writes);
            await Task.Delay(20);
            return stored = "sub";
        }

        var results = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => converge.Once("k", Find, Write, CancellationToken.None)));

        Assert.AreEqual(1, writes);
        Assert.IsTrue(results.All(r => r.Value == "sub"));
        Assert.AreEqual(1, results.Count(r => r.Created));
    }

    [TestMethod]
    public async Task DroppedConnectionAfterProviderActedIsASuccess()
    {
        var converge = new Converge();
        string? stored = null;

        var result = await converge.Once<string>("k2",
            _ => Task.FromResult(stored),
            _ =>
            {
                stored = "landed"; // the provider acted, then the connection died
                throw new SdkConnectionException("dropped") { Method = System.Net.Http.HttpMethod.Post, RequestUri = new Uri("https://x.test/") };
            }, CancellationToken.None);

        Assert.AreEqual("landed", result.Value);
        Assert.IsFalse(result.Created);
    }

    [TestMethod]
    public async Task RefusalWithNothingHeldStands()
    {
        var converge = new Converge();
        await Assert.ThrowsExceptionAsync<SdkConnectionException>(() => converge.Once<string>("k3",
            _ => Task.FromResult<string?>(null),
            _ => throw new SdkConnectionException("down") { Method = System.Net.Http.HttpMethod.Post, RequestUri = new Uri("https://x.test/") }, CancellationToken.None));
    }
}

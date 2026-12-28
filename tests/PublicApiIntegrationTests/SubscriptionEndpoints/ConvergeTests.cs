using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Linq;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class ConvergeTests
{
    private sealed record Record(int Id);

    [TestMethod]
    public async Task ConcurrentCallersOfOneKeyWriteOnce()
    {
        var converge = new Converge();
        Record? stored = null;
        var writes = 0;

        Task<Record?> Find(CancellationToken _) => Task.FromResult(stored);
        async Task<Record> Write(CancellationToken _)
        {
            Interlocked.Increment(ref writes);
            await Task.Delay(50);
            return stored = new Record(1);
        }

        var results = await Task.WhenAll(Enumerable.Range(0, 5)
            .Select(_ => converge.Once("k", Find, Write, CancellationToken.None)));

        Assert.AreEqual(1, writes);
        Assert.IsTrue(results.All(r => r.Id == 1));
    }

    [TestMethod]
    public async Task DroppedWriteThatLandedIsAnsweredWithTheRecord()
    {
        var converge = new Converge();
        Record? stored = null;

        var result = await converge.Once("k2",
            _ => Task.FromResult(stored),
            _ =>
            {
                stored = new Record(7);            // the provider acted ...
                throw new MaxioAdvancedBilling.Core.Exceptions.SdkConnectionException("dropped") { Method = HttpMethod.Post, RequestUri = new System.Uri("https://example.test/x") }; // ... but the connection died
            },
            CancellationToken.None);

        Assert.AreEqual(7, result.Id);
    }
}

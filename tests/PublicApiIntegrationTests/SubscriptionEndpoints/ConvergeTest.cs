using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class ConvergeTest
{
    private sealed record Held(int Id);

    [TestMethod]
    public async Task ConcurrentCallersOfOneKeyWriteOnce()
    {
        var converge = new Converge();
        Held? store = null;
        var writes = 0;

        Task<Held> Call() => converge.Once("k",
            _ => Task.FromResult(store),
            async _ => { await Task.Delay(50); Interlocked.Increment(ref writes); return store = new Held(1); },
            CancellationToken.None);

        var results = await Task.WhenAll(Call(), Call(), Call());

        Assert.AreEqual(1, writes);
        foreach (var r in results) Assert.AreEqual(1, r.Id);
    }
}

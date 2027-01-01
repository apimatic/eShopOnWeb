using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Subscriptions;

[TestClass]
public class InFlightTests
{
    [TestMethod]
    public async Task OverlappingCallsShareOneRunAndAnsweredCallsAreNotReplayed()
    {
        var inFlight = new InFlight();
        var runs = 0;
        var gate = new TaskCompletionSource();
        Task<int> Call() => inFlight.Share("k", async () => { Interlocked.Increment(ref runs); await gate.Task; return runs; });

        var a = Call();
        var b = Call();
        gate.SetResult();
        Assert.AreEqual(1, await a);
        Assert.AreEqual(1, await b);
        Assert.AreEqual(1, runs);

        // once answered, the next request is new work
        await Call();
        Assert.AreEqual(2, runs);
    }
}

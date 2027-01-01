using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Billing;

[TestClass]
public class InFlightTests
{
    [TestMethod]
    public async Task OverlappingCallsShareOneRunAndAnswer()
    {
        var inFlight = new InFlight();
        var runs = 0;
        var gate = new TaskCompletionSource();

        Task<int> Call() => inFlight.Share("k", async () =>
        {
            Interlocked.Increment(ref runs);
            await gate.Task;
            return 42;
        });

        var a = Call();
        var b = Call();
        gate.SetResult();

        Assert.AreEqual(42, await a);
        Assert.AreEqual(42, await b);
        Assert.AreEqual(1, runs);
    }

    [TestMethod]
    public async Task ALaterCallIsNewWork()
    {
        var inFlight = new InFlight();
        var runs = 0;
        Task<int> Call() => inFlight.Share("k", () => Task.FromResult(Interlocked.Increment(ref runs)));

        Assert.AreEqual(1, await Call());
        Assert.AreEqual(2, await Call());
    }
}

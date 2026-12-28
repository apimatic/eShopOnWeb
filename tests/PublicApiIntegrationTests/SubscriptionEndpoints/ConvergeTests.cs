using System;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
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
        string? held = null;
        var writes = 0;

        Task<string> Call() => converge.Once<string>("k",
            _ => Task.FromResult(held),
            async _ => { await Task.Delay(50); Interlocked.Increment(ref writes); held = "sub"; return held; },
            CancellationToken.None);

        var results = await Task.WhenAll(Call(), Call(), Call());

        Assert.AreEqual(1, writes);
        CollectionAssert.AreEqual(new[] { "sub", "sub", "sub" }, results);
    }

    [TestMethod]
    public async Task DroppedWriteThatLandedIsTheSuccess()
    {
        var converge = new Converge();
        string? held = null;

        var result = await converge.Once<string>("k",
            _ => Task.FromResult(held),
            _ => { held = "sub"; throw new SdkConnectionException("dropped") { Method = System.Net.Http.HttpMethod.Post, RequestUri = new Uri("https://x.invalid/") }; },
            CancellationToken.None);

        Assert.AreEqual("sub", result);
    }

    [TestMethod]
    public async Task RefusalWithNothingHeldStands()
    {
        var converge = new Converge();
        await Assert.ThrowsExceptionAsync<SdkConnectionException>(() => converge.Once<string>("k",
            _ => Task.FromResult<string?>(null),
            _ => throw new SdkConnectionException("down") { Method = System.Net.Http.HttpMethod.Post, RequestUri = new Uri("https://x.invalid/") },
            CancellationToken.None));
    }
}

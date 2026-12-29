using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Subscriptions;

[TestClass]
public class ConvergeAndSettingsTests
{
    private static SdkConnectionException Dropped() =>
        new("dropped", new System.Net.Http.HttpRequestException())
        {
            Method = System.Net.Http.HttpMethod.Post,
            RequestUri = new Uri("https://example.test/")
        };

    [TestMethod]
    public async Task ConcurrentCallersOfOneKeyWriteOnce()
    {
        var converge = new Converge();
        string? record = null;
        var writes = 0;

        Task<string> Call() => converge.Once("k",
            find: _ => Task.FromResult(record),
            write: async _ => { await Task.Delay(50); Interlocked.Increment(ref writes); record = "r"; return record; },
            CancellationToken.None);

        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Call()));

        Assert.AreEqual(1, writes);
        Assert.IsTrue(results.All(r => r == "r"));
    }

    [TestMethod]
    public async Task DroppedWriteThatLandedIsTheSuccess()
    {
        var converge = new Converge();
        string? record = null;

        var result = await converge.Once("k2",
            find: _ => Task.FromResult(record),
            write: _ => { record = "landed"; throw Dropped(); },
            CancellationToken.None);

        Assert.AreEqual("landed", result);
    }

    [TestMethod]
    public async Task RealRefusalStands()
    {
        var converge = new Converge();
        await Assert.ThrowsExceptionAsync<SdkConnectionException>(() => converge.Once<string>("k3",
            find: _ => Task.FromResult<string?>(null),
            write: _ => throw Dropped(),
            CancellationToken.None));
    }

    [TestMethod]
    public void SettingsRequireKeysAndAbsoluteBaseUrl()
    {
        Assert.ThrowsException<InvalidOperationException>(() => new MaxioSettings().Validate());
        var ok = new MaxioSettings { ApiKey = "a", Subdomain = "b", ProductFamilyHandle = "c" };
        ok.Validate();
        ok.BaseUrl = "not a url";
        Assert.ThrowsException<InvalidOperationException>(() => ok.Validate());
        ok.BaseUrl = "http://localhost:1234";
        ok.Validate();
    }
}

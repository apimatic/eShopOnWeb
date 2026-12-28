using System;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class ConvergeAndSettingsTests
{
    private static SdkConnectionException Dropped() =>
        new("dropped") { Method = HttpMethod.Post, RequestUri = new Uri("https://example.invalid/") };

    [TestMethod]
    public async Task ConcurrentCallersOfOneKeyWriteOnce()
    {
        var converge = new Converge();
        string? stored = null;
        var writes = 0;

        Task<string> Call() => converge.Once("k",
            _ => Task.FromResult(stored),
            async _ => { Interlocked.Increment(ref writes); await Task.Delay(50); stored = "record"; return stored; },
            CancellationToken.None);

        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Call()));

        Assert.AreEqual(1, writes);
        Assert.IsTrue(results.All(r => r == "record"));
    }

    [TestMethod]
    public async Task DroppedWriteThatLandedIsAnswerWithTheRecordFound()
    {
        var converge = new Converge();
        string? stored = null;

        var result = await converge.Once<string>("k2",
            _ => Task.FromResult(stored),
            _ =>
            {
                stored = "landed";   // the provider acted, then the connection died
                throw Dropped();
            },
            CancellationToken.None);

        Assert.AreEqual("landed", result);
    }

    [TestMethod]
    public async Task DroppedWriteThatDidNotLandStillFails()
    {
        var converge = new Converge();
        await Assert.ThrowsExceptionAsync<SdkConnectionException>(() => converge.Once<string>("k3",
            _ => Task.FromResult<string?>(null),
            _ => throw Dropped(),
            CancellationToken.None));
    }

    [TestMethod]
    public void SettingsRefuseMissingKeys()
    {
        var ok = new MaxioSettings { ApiKey = "a", Subdomain = "b", ProductFamilyHandle = "c" };
        ok.Validate();
        foreach (var bad in new[]
        {
            new MaxioSettings { Subdomain = "b", ProductFamilyHandle = "c" },
            new MaxioSettings { ApiKey = " ", Subdomain = "b", ProductFamilyHandle = "c" },
            new MaxioSettings { ApiKey = "a", ProductFamilyHandle = "c" },
            new MaxioSettings { ApiKey = "a", Subdomain = "b" },
            new MaxioSettings { ApiKey = "a", Subdomain = "b", ProductFamilyHandle = "c", BaseUrl = "not a url" },
        })
        {
            Assert.ThrowsException<InvalidOperationException>(() => bad.Validate());
        }
    }
}

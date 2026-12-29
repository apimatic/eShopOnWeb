using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Subscriptions;

[TestClass]
public class SettleTests
{
    private sealed record Held(int Id);

    [TestMethod]
    public async Task ConcurrentCallersOfOneKeyWriteOnce()
    {
        var settle = new Settle();
        Held? stored = null;
        var writes = 0;
        Task<Held> Call() => settle.Once("k", _ => Task.FromResult(stored),
            async (once, _) => { Interlocked.Increment(ref writes); await Task.Delay(50); return stored = new Held(1); },
            CancellationToken.None);

        var results = await Task.WhenAll(Call(), Call(), Call());

        Assert.AreEqual(1, writes);
        Assert.IsTrue(Array.TrueForAll(results, r => r.Id == 1));
    }

    [TestMethod]
    public async Task DroppedConnectionAfterTheWriteLandedIsASuccess()
    {
        var settle = new Settle();
        Held? stored = null;
        var result = await settle.Once("k", _ => Task.FromResult(stored),
            (once, _) =>
            {
                Assert.AreEqual(0, once.MaxRetries);          // sent once
                stored = new Held(7);                          // the provider acted...
                throw new SdkConnectionException("dropped")    // ...then the connection died
                {
                    Method = HttpMethod.Post,
                    RequestUri = new Uri("https://example.test/x"),
                };
            }, CancellationToken.None);
        Assert.AreEqual(7, result.Id);
    }

    [TestMethod]
    public async Task DroppedConnectionWhenNothingLandedStands()
    {
        var settle = new Settle();
        await Assert.ThrowsExceptionAsync<SdkConnectionException>(() => settle.Once<Held>("k", _ => Task.FromResult<Held?>(null),
            (once, _) => throw new SdkConnectionException("dropped")
            {
                Method = HttpMethod.Post,
                RequestUri = new Uri("https://example.test/x"),
            }, CancellationToken.None));
    }
}

[TestClass]
public class MaxioOptionsValidatorTests
{
    private static readonly MaxioOptionsValidator V = new();

    [TestMethod]
    public void MissingKeyOrFamilyOrSiteFailsStartup() =>
        Assert.IsTrue(V.Validate(null, new MaxioOptions()).Failed);

    [TestMethod]
    public void BaseUrlReplacesSubdomainRequirement() =>
        Assert.IsTrue(V.Validate(null, new MaxioOptions { ApiKey = "k", ProductFamilyHandle = "f", BaseUrl = "https://x.test" }).Succeeded);

    [TestMethod]
    public void BlankApiKeyFails() =>
        Assert.IsTrue(V.Validate(null, new MaxioOptions { ApiKey = " ", ProductFamilyHandle = "f", Subdomain = "s" }).Failed);
}

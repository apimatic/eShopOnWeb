using System;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MaxioSupportTests
{
    private static SdkConnectionException Dropped() => new("POST https://x/ could not be sent: reset")
    {
        Method = HttpMethod.Post,
        RequestUri = new Uri("https://x/")
    };

    [TestMethod]
    public async Task Converge_ReturnsExistingRecordWithoutWriting()
    {
        var c = new Converge();
        var writes = 0;
        var r = await c.Once("k", _ => Task.FromResult<string?>("found"), _ => { writes++; return Task.FromResult("new"); }, default);
        Assert.AreEqual("found", r);
        Assert.AreEqual(0, writes);
        Assert.AreEqual(0, c.ActiveKeys);
    }

    [TestMethod]
    public async Task Converge_DroppedWriteThatLanded_AnswersWithTheRecord()
    {
        var c = new Converge();
        var finds = 0;
        var r = await c.Once<string>("k", _ => Task.FromResult<string?>(++finds == 1 ? null : "landed"),
            _ => throw Dropped(), default);
        Assert.AreEqual("landed", r);
    }

    [TestMethod]
    public async Task Converge_DroppedWriteThatDidNotLand_RethrowsAndLeavesNoKey()
    {
        var c = new Converge();
        await Assert.ThrowsExceptionAsync<SdkConnectionException>(() =>
            c.Once<string>("k", _ => Task.FromResult<string?>(null), _ => throw Dropped(), default));
        Assert.AreEqual(0, c.ActiveKeys);
    }

    [TestMethod]
    public async Task Converge_ConcurrentCallersWriteOnce()
    {
        var c = new Converge();
        string? stored = null;
        var writes = 0;
        Task<string?> Find(CancellationToken _) => Task.FromResult(stored);
        async Task<string> Write(CancellationToken _) { await Task.Delay(50); Interlocked.Increment(ref writes); return stored = "made"; }
        var results = await Task.WhenAll(new[] { 1, 2, 3, 4, 5 }.Select(_ => c.Once("k", Find, Write, default)));
        Assert.AreEqual(1, writes);
        Assert.IsTrue(results.All(x => x == "made"));
        Assert.AreEqual(0, c.ActiveKeys);
    }

    [TestMethod]
    public void Validator_RejectsMissingSettings_AndAcceptsBaseUrlInsteadOfSubdomain()
    {
        var v = new MaxioSettingsValidator();
        Assert.IsTrue(v.Validate(null, new MaxioSettings()).Failed);
        Assert.IsTrue(v.Validate(null, new MaxioSettings { ApiKey = " ", Subdomain = "s", ProductFamilyHandle = "f" }).Failed);
        Assert.IsTrue(v.Validate(null, new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f" }).Failed);
        Assert.IsTrue(v.Validate(null, new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f", BaseUrl = "not a url" }).Failed);
        Assert.IsTrue(v.Validate(null, new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "f" }).Succeeded);
        Assert.IsTrue(v.Validate(null, new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f", BaseUrl = "http://localhost:1234" }).Succeeded);
    }
}

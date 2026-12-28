using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class ConvergeAndSettingsTests
{
    private sealed class Record { }

    [TestMethod]
    public async Task ConcurrentCallersOfOneKeyWriteOnceAndAllGetTheRecord()
    {
        var converge = new Converge();
        Record? stored = null;
        var writes = 0;

        Task<Record> Call() => converge.Once("k",
            _ => Task.FromResult(stored),
            async _ =>
            {
                Interlocked.Increment(ref writes);
                await Task.Delay(50);
                return stored = new Record();
            }, CancellationToken.None);

        var results = await Task.WhenAll(Call(), Call(), Call());

        Assert.AreEqual(1, writes);
        foreach (var r in results) Assert.AreSame(results[0], r);
    }

    [TestMethod]
    public async Task RecordFoundIsTheSuccessWithoutWriting()
    {
        var existing = new Record();
        var result = await new Converge().Once<Record>("k", _ => Task.FromResult<Record?>(existing),
            _ => throw new InvalidOperationException("must not write"), CancellationToken.None);
        Assert.AreSame(existing, result);
    }

    [TestMethod]
    public void SettingsRequireKeyFamilyAndSubdomainOrBaseUrl()
    {
        var v = new MaxioSettingsValidator();
        Assert.IsTrue(v.Validate(null, new MaxioSettings()).Failed);
        Assert.IsTrue(v.Validate(null, new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f" }).Failed);
        Assert.IsTrue(v.Validate(null, new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f", Subdomain = "s" }).Succeeded);
        Assert.IsTrue(v.Validate(null, new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f", BaseUrl = "https://x.test" }).Succeeded);
        Assert.IsTrue(v.Validate(null, new MaxioSettings { ApiKey = " ", ProductFamilyHandle = "f", Subdomain = "s" }).Failed);
        Assert.IsTrue(v.Validate(null, new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f", BaseUrl = "not a url" }).Failed);
    }
}

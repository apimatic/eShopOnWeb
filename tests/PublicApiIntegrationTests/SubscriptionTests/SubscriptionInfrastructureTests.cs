using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionTests;

[TestClass]
public class SubscriptionInfrastructureTests
{
    [TestMethod]
    public async Task Converge_ConcurrentCallersOfOneKey_WriteOnce()
    {
        var converge = new Converge();
        string? record = null;
        var writes = 0;

        Task<string?> Find(CancellationToken _) => Task.FromResult(record);
        async Task<string> Write(CancellationToken _)
        {
            Interlocked.Increment(ref writes);
            await Task.Delay(50);
            return record = "sub-1";
        }

        var results = await Task.WhenAll(Enumerable.Range(0, 5)
            .Select(_ => converge.Once("k", Find, Write, CancellationToken.None)));

        Assert.AreEqual(1, writes);
        Assert.IsTrue(results.All(r => r == "sub-1"));
    }

    [TestMethod]
    public async Task Converge_RefusedWriteThatLanded_ReturnsTheRecord()
    {
        var converge = new Converge();
        string? record = null;
        var result = await converge.Once<string>("k", _ => Task.FromResult(record),
            _ =>
            {
                record = "landed";
                throw new MaxioAdvancedBilling.Core.Exceptions.SdkConnectionException("dropped")
                { Method = System.Net.Http.HttpMethod.Post, RequestUri = new Uri("https://x/y") };
            }, CancellationToken.None);
        Assert.AreEqual("landed", result);
    }

    [TestMethod]
    public void Settings_MissingValues_AreRejected()
    {
        var v = new MaxioSettingsValidator();
        Assert.IsTrue(v.Validate(null, new MaxioSettings()).Failed);
        Assert.IsTrue(v.Validate(null, new MaxioSettings { ApiKey = " ", ProductFamilyHandle = "f", Subdomain = "s" }).Failed);
        Assert.IsTrue(v.Validate(null, new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f" }).Failed);
        Assert.IsTrue(v.Validate(null, new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f", BaseUrl = "https://mock.local" }).Succeeded);
        Assert.IsTrue(v.Validate(null, new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f", Subdomain = "s" }).Succeeded);
    }
}

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionInfrastructureTests
{
    [TestMethod]
    public void Settings_ReportMissingKeysWithoutValues()
    {
        var problems = new MaxioSettings { ApiKey = "secret-value" }.Validate();
        Assert.IsTrue(problems.Count >= 2);
        Assert.IsFalse(string.Join(";", problems).Contains("secret-value"));
    }

    [TestMethod]
    public void Settings_BaseUrlReplacesSubdomainRequirement()
    {
        var s = new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f", BaseUrl = "https://example.test" };
        Assert.AreEqual(0, s.Validate().Count);
        s.BaseUrl = "not a url";
        Assert.AreEqual(1, s.Validate().Count);
    }

    [TestMethod]
    public async Task Converge_ConcurrentCallersWriteOnce()
    {
        var converge = new Converge();
        string? record = null;
        var writes = 0;
        Task<string> Call() => converge.Once<string>("k",
            _ => Task.FromResult(record),
            async _ => { Interlocked.Increment(ref writes); await Task.Delay(50); return record = "done"; },
            CancellationToken.None);

        var results = await Task.WhenAll(Call(), Call(), Call());
        Assert.AreEqual(1, writes);
        CollectionAssert.AreEqual(new[] { "done", "done", "done" }, results);
    }

    [TestMethod]
    public async Task Converge_FindsLandedRecordAfterTransportFailure()
    {
        var converge = new Converge();
        string? record = null;
        var result = await converge.Once<string>("k2",
            _ => Task.FromResult(record),
            _ =>
            {
                record = "landed";   // provider acted, then the connection dropped
                throw new MaxioAdvancedBilling.Core.Exceptions.SdkConnectionException("dropped")
                {
                    Method = System.Net.Http.HttpMethod.Post,
                    RequestUri = new Uri("https://x.test/"),
                };
            },
            CancellationToken.None);
        Assert.AreEqual("landed", result);
    }
}

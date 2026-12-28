using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Maxio;

[TestClass]
public class ConvergeTests
{
    private class Record { public int N; }

    [TestMethod]
    public async Task ConcurrentCallersOfOneKeyWriteOnce()
    {
        var converge = new Converge();
        Record? held = null;
        var writes = 0;

        Task<Record> Call() => converge.Once("k",
            find: _ => Task.FromResult(held),
            write: async _ => { await Task.Delay(50); Interlocked.Increment(ref writes); return held = new Record { N = writes }; },
            CancellationToken.None);

        var results = await Task.WhenAll(Call(), Call(), Call());
        Assert.AreEqual(1, writes);
        Assert.IsTrue(results[0] == results[1] && results[1] == results[2]);
    }

    [TestMethod]
    public async Task RefusedWriteIsAnsweredWithWhatTheProviderHolds()
    {
        var converge = new Converge();
        var existing = new Record { N = 7 };
        var finds = 0;
        var result = await converge.Once("k2",
            find: _ => Task.FromResult(Interlocked.Increment(ref finds) == 1 ? null : existing),
            write: _ => throw new MaxioAdvancedBilling.Core.Exceptions.SdkConnectionException("dropped") { Method = System.Net.Http.HttpMethod.Post, RequestUri = new Uri("https://x.test/") },
            CancellationToken.None);
        Assert.AreSame(existing, result);
    }
}

[TestClass]
public class MaxioSettingsValidatorTests
{
    private readonly MaxioSettingsValidator _validator = new();

    [TestMethod]
    public void BlankRequiredSettingsFailValidation()
    {
        Assert.IsTrue(_validator.Validate(null, new MaxioSettings()).Failed);
        Assert.IsTrue(_validator.Validate(null, new MaxioSettings { ApiKey = "k", Subdomain = " ", ProductFamilyHandle = "f" }).Failed);
    }

    [TestMethod]
    public void CompleteSettingsPassAndBaseUrlMustBeAbsolute()
    {
        var ok = new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "f" };
        Assert.IsTrue(_validator.Validate(null, ok).Succeeded);
        ok.BaseUrl = "not a url";
        Assert.IsTrue(_validator.Validate(null, ok).Failed);
        ok.BaseUrl = "http://localhost:9999";
        Assert.IsTrue(_validator.Validate(null, ok).Succeeded);
    }
}

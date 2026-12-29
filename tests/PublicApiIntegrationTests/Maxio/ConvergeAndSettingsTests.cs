using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Maxio;

[TestClass]
public class ConvergeAndSettingsTests
{
    private class Record { public int N; }

    [TestMethod]
    public async Task ConcurrentCallersOfOneKeyWriteOnce()
    {
        var converge = new Converge();
        Record? stored = null;
        var writes = 0;

        Task<Record> Call() => converge.Once("k",
            _ => Task.FromResult(stored),
            async _ => { await Task.Delay(50); Interlocked.Increment(ref writes); stored = new Record { N = writes }; return stored; },
            CancellationToken.None);

        var results = await Task.WhenAll(Call(), Call(), Call(), Call());

        Assert.AreEqual(1, writes);
        foreach (var r in results) Assert.AreSame(stored, r);
    }

    [TestMethod]
    public async Task FailedWriteThatLandedIsAnsweredWithTheProviderRecord()
    {
        var converge = new Converge();
        Record? stored = null;

        var result = await converge.Once("k2",
            _ => Task.FromResult(stored),
            _ => { stored = new Record { N = 7 }; throw new MaxioAdvancedBilling.Core.Exceptions.SdkConnectionException("dropped") { Method = System.Net.Http.HttpMethod.Post, RequestUri = new Uri("https://x.test/") }; },
            CancellationToken.None);

        Assert.AreEqual(7, result.N);
    }

    [TestMethod]
    public async Task RefusalWithNoRecordStands()
    {
        var converge = new Converge();
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => converge.Once<Record>("k3",
            _ => Task.FromResult<Record?>(null),
            _ => throw new InvalidOperationException("boom"),
            CancellationToken.None));
    }

    [DataTestMethod]
    [DataRow(null, "s", "f", null)]
    [DataRow("  ", "s", "f", null)]
    [DataRow("k", null, "f", null)]
    [DataRow("k", "s", "", null)]
    [DataRow("k", "s", "f", "not a url")]
    public void InvalidSettingsFailFast(string? key, string? sub, string? family, string? baseUrl)
    {
        var s = new MaxioSettings { ApiKey = key, Subdomain = sub, ProductFamilyHandle = family, BaseUrl = baseUrl };
        Assert.ThrowsException<InvalidOperationException>(s.Validate);
    }

    [TestMethod]
    public void BaseUrlReplacesSubdomainRequirement()
    {
        new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f", BaseUrl = "https://example.test" }.Validate();
    }
}

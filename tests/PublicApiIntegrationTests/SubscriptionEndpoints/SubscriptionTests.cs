using System;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MaxioSettingsTests
{
    [TestMethod]
    [DataRow(null, "site", "family")]
    [DataRow(" ", "site", "family")]
    [DataRow("key", "", "family")]
    [DataRow("key", "site", null)]
    public void MissingRequiredSettingFailsFast(string? key, string? site, string? family)
    {
        var settings = new MaxioSettings { ApiKey = key, Subdomain = site, ProductFamilyHandle = family };
        Assert.ThrowsException<InvalidOperationException>(settings.Validate);
    }

    [TestMethod]
    public void BaseUrlIsOptionalButMustBeAbsolute()
    {
        new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "f" }.Validate();
        new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "f", BaseUrl = "http://localhost:1/x" }.Validate();
        Assert.ThrowsException<InvalidOperationException>(
            new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "f", BaseUrl = "not a url" }.Validate);
    }
}

[TestClass]
public class ConvergeTests
{
    private static SdkConnectionException Dropped() => new("dropped")
    {
        Method = System.Net.Http.HttpMethod.Post,
        RequestUri = new Uri("https://example.test/x"),
    };

    [TestMethod]
    public async Task ExistingRecordIsReturnedWithoutWriting()
    {
        var writes = 0;
        var result = await new Converge().Once("k", _ => Task.FromResult<string?>("found"),
            _ => { writes++; return Task.FromResult("new"); }, CancellationToken.None);
        Assert.AreEqual("found", result);
        Assert.AreEqual(0, writes);
    }

    [TestMethod]
    public async Task DroppedWriteThatLandedIsAnsweredWithTheRecord()
    {
        var finds = 0;
        var result = await new Converge().Once<string>("k",
            _ => Task.FromResult<string?>(++finds == 1 ? null : "landed"),
            _ => throw Dropped(), CancellationToken.None);
        Assert.AreEqual("landed", result);
    }

    [TestMethod]
    public async Task DroppedWriteThatDidNotLandStillFails()
    {
        await Assert.ThrowsExceptionAsync<SdkConnectionException>(() => new Converge().Once<string>("k",
            _ => Task.FromResult<string?>(null), _ => throw Dropped(), CancellationToken.None));
    }

    [TestMethod]
    public async Task ConcurrentCallersOfOneKeyWriteOnce()
    {
        string? record = null;
        var writes = 0;
        var converge = new Converge();
        Task<string> Call() => converge.Once("k",
            _ => Task.FromResult(record),
            async _ => { Interlocked.Increment(ref writes); await Task.Delay(50); return record = "created"; },
            CancellationToken.None);
        var results = await Task.WhenAll(Call(), Call(), Call(), Call());
        Assert.AreEqual(1, writes);
        CollectionAssert.AreEqual(new[] { "created", "created", "created", "created" }, results);
    }
}

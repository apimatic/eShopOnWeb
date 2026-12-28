using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionTests;

[TestClass]
public class ConvergeTests
{
    private sealed class Record { }

    [TestMethod]
    public async Task ConcurrentCallersOfOneKeyWriteOnce()
    {
        var converge = new Converge();
        Record? stored = null;
        var writes = 0;

        Task<Record> Call() => converge.Once<Record>("k",
            find: _ => Task.FromResult(stored),
            write: async _ => { Interlocked.Increment(ref writes); await Task.Delay(50); return stored = new Record(); },
            _ => false, CancellationToken.None);

        var results = await Task.WhenAll(Call(), Call(), Call());

        Assert.AreEqual(1, writes);
        Assert.AreSame(results[0], results[1]);
        Assert.AreSame(results[0], results[2]);
        Assert.AreEqual(0, converge.ActiveKeys, "idle keys must be evicted");
    }

    [TestMethod]
    public async Task RefusalIsSettledAgainstTheProviderRecord()
    {
        var converge = new Converge();
        var landed = new Record();
        var finds = 0;

        var result = await converge.Once<Record>("k",
            find: _ => Task.FromResult(++finds == 1 ? null : landed),
            write: _ => throw new InvalidOperationException("connection dropped after the provider acted"),
            _ => true, CancellationToken.None);

        Assert.AreSame(landed, result);
    }

    [TestMethod]
    public async Task RefusalStandsWhenNothingLanded()
    {
        var converge = new Converge();
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => converge.Once<Record>("k",
            find: _ => Task.FromResult<Record?>(null),
            write: _ => throw new InvalidOperationException("refused"),
            _ => true, CancellationToken.None));
        Assert.AreEqual(0, converge.ActiveKeys);
    }

    [TestMethod]
    public void SettingsRefuseMissingValuesAndBadBaseUrl()
    {
        Assert.ThrowsException<InvalidOperationException>(() => new MaxioSettings().Validate());
        var ok = new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "f" };
        ok.Validate();
        Assert.ThrowsException<InvalidOperationException>(() =>
            new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "f", BaseUrl = "not a url" }.Validate());
        new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f", BaseUrl = "https://example.test" }.Validate();
    }
}

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionTests;

[TestClass]
public class ConvergeTests
{
    private sealed record Row(string Key);

    [TestMethod]
    public async Task ConcurrentCallersOfOneKeyWriteOnceAndAllGetTheRecord()
    {
        var converge = new Converge();
        Row? stored = null;
        var writes = 0;

        Task<Row> Call() => converge.Once("k",
            _ => Task.FromResult(stored),
            async _ => { await Task.Delay(50); Interlocked.Increment(ref writes); return stored = new Row("k"); },
            CancellationToken.None);

        var results = await Task.WhenAll(Call(), Call(), Call());

        Assert.AreEqual(1, writes);
        Assert.IsTrue(Array.TrueForAll(results, r => r.Key == "k"));
    }

    [TestMethod]
    public async Task AnExistingRecordIsTheSuccessWithoutWriting()
    {
        var converge = new Converge();
        var result = await converge.Once("k", _ => Task.FromResult<Row?>(new Row("found")),
            _ => throw new AssertFailedException("must not write"), CancellationToken.None);
        Assert.AreEqual("found", result.Key);
    }

    [TestMethod]
    public async Task AFailedWriteIsAnErrorWhenNothingHoldsTheKey()
    {
        var converge = new Converge();
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => converge.Once<Row>("k",
            _ => Task.FromResult<Row?>(null), _ => throw new InvalidOperationException(), CancellationToken.None));
    }
}

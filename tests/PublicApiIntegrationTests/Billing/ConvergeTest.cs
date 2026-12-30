using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Billing;

[TestClass]
public class ConvergeTest
{
    private readonly Converge _converge = new(NullLogger<Converge>.Instance);

    private static SdkConnectionException Dropped() =>
        new("POST https://maxio.invalid/subscriptions.json could not be sent: connection reset")
        {
            Method = HttpMethod.Post,
            RequestUri = new Uri("https://maxio.invalid/subscriptions.json"),
        };

    [TestMethod]
    public async Task AnExistingRecordIsTheSuccessAndNoWriteHappens()
    {
        var writes = 0;
        var result = await _converge.Once("k",
            _ => Task.FromResult<string?>("existing"),
            _ => { writes++; return Task.FromResult("new"); },
            CancellationToken.None);

        Assert.AreEqual("existing", result.Value);
        Assert.IsFalse(result.Created);
        Assert.AreEqual(0, writes);
    }

    [TestMethod]
    public async Task AWriteWhoseConnectionDroppedIsSettledByTheReFind()
    {
        string? held = null;
        var result = await _converge.Once("k",
            _ => Task.FromResult(held),
            _ => { held = "landed"; throw Dropped(); },
            CancellationToken.None);

        Assert.AreEqual("landed", result.Value);
        Assert.IsFalse(result.Created);
    }

    [TestMethod]
    public async Task TheErrorStandsWhenTheReFindIsEmpty()
    {
        await Assert.ThrowsExceptionAsync<SdkConnectionException>(() => _converge.Once<string>("k",
            _ => Task.FromResult<string?>(null),
            _ => throw Dropped(),
            CancellationToken.None));
    }

    [TestMethod]
    public async Task ANonProviderFailureIsNotSwallowed()
    {
        var finds = 0;
        await Assert.ThrowsExceptionAsync<BillingException>(() => _converge.Once<string>("k",
            _ => { finds++; return Task.FromResult<string?>(null); },
            _ => throw BillingException.Conflict("no"),
            CancellationToken.None));
        Assert.AreEqual(1, finds);
    }

    [TestMethod]
    public async Task ConcurrentCallersOfOneKeyWriteOnce()
    {
        string? held = null;
        var writes = 0;
        Task<ConvergeResult<string>> Call() => _converge.Once("same",
            _ => Task.FromResult(held),
            async _ => { Interlocked.Increment(ref writes); await Task.Delay(100); held = "one"; return held; },
            CancellationToken.None);

        var results = await Task.WhenAll(Call(), Call(), Call(), Call());

        Assert.AreEqual(1, writes);
        CollectionAssert.AreEqual(new[] { "one", "one", "one", "one" }, Array.ConvertAll(results, r => r.Value));
    }

    [TestMethod]
    public async Task AFailedCallLeavesNothingBehindThatBlocksTheNextAttempt()
    {
        await Assert.ThrowsExceptionAsync<SdkConnectionException>(() => _converge.Once<string>("k",
            _ => Task.FromResult<string?>(null), _ => throw Dropped(), CancellationToken.None));

        var result = await _converge.Once("k",
            _ => Task.FromResult<string?>(null), _ => Task.FromResult("ok"), CancellationToken.None);

        Assert.AreEqual("ok", result.Value);
        Assert.IsTrue(result.Created);
    }
}

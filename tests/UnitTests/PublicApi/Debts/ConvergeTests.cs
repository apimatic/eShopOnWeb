using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Debts;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.PublicApi.Debts;

public class ConvergeTests
{
    private sealed record Record(string Key);

    [Fact]
    public async Task ARecordFoundFirstIsTheSuccessAndNothingIsWritten()
    {
        var converge = new Converge();
        var writes = 0;

        var result = await converge.Once("k",
            _ => Task.FromResult<Record?>(new Record("k")),
            _ => { writes++; return Task.FromResult(new Record("new")); },
            _ => true, CancellationToken.None);

        Assert.Equal("k", result.Key);
        Assert.Equal(0, writes);
    }

    [Fact]
    public async Task AFailedWriteThatLandedIsTheSuccess()
    {
        var converge = new Converge();
        var finds = 0;

        var result = await converge.Once("k",
            _ => Task.FromResult(finds++ == 0 ? null : new Record("landed")),
            _ => throw new TimeoutException(),
            ex => ex is TimeoutException, CancellationToken.None);

        Assert.Equal("landed", result.Key);
    }

    [Fact]
    public async Task ARealRefusalStandsWhenNothingHoldsTheKey()
    {
        var converge = new Converge();

        await Assert.ThrowsAsync<InvalidOperationException>(() => converge.Once<Record>("k",
            _ => Task.FromResult<Record?>(null),
            _ => throw new InvalidOperationException(),
            _ => true, CancellationToken.None));
    }

    [Fact]
    public async Task CallersOfOneKeyTakeTurnsSoOnlyOneWrites()
    {
        var converge = new Converge();
        Record? stored = null;
        var writes = 0;

        var calls = Enumerable.Range(0, 5).Select(_ => converge.Once("same",
            _ => Task.FromResult(stored),
            async _ =>
            {
                Interlocked.Increment(ref writes);
                await Task.Delay(20);
                return stored = new Record("same");
            },
            _ => false, CancellationToken.None));

        var results = await Task.WhenAll(calls);

        Assert.Equal(1, writes);
        Assert.All(results, r => Assert.Equal("same", r.Key));
    }

    [Fact]
    public async Task ATurnIsReleasedSoTheNextCallerGetsIt()
    {
        var converge = new Converge();

        using (await converge.TakeTurnAsync("t", CancellationToken.None))
        {
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using (await converge.TakeTurnAsync("t", cts.Token))
        {
        }
    }
}

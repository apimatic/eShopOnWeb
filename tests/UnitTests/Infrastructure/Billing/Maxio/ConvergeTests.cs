using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing.Maxio;

public class ConvergeTests
{
    private sealed record Item(string Id);

    [Fact]
    public async Task FoundRecordIsTheSuccessAndNothingIsWritten()
    {
        var writes = 0;
        var result = await new Converge().Once<Item>("k",
            _ => Task.FromResult<Item?>(new Item("existing")),
            _ => { writes++; return Task.FromResult(new Item("new")); },
            _ => true, TimeSpan.FromSeconds(1), CancellationToken.None);

        Assert.Equal(ConvergeOutcome.Found, result.Outcome);
        Assert.Equal(0, writes);
    }

    [Fact]
    public async Task ARefusedWriteIsSettledByTheRefind()
    {
        Item? stored = null;
        var result = await new Converge().Once<Item>("k",
            _ => Task.FromResult(stored),
            _ => { stored = new Item("landed"); throw new InvalidOperationException("dropped"); },
            ex => ex is InvalidOperationException, TimeSpan.FromSeconds(1), CancellationToken.None);

        Assert.Equal(ConvergeOutcome.Recovered, result.Outcome);
        Assert.Equal("landed", result.Value.Id);
    }

    [Fact]
    public async Task TheErrorStandsWhenTheRefindIsEmpty()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => new Converge().Once<Item>("k",
            _ => Task.FromResult<Item?>(null),
            _ => throw new InvalidOperationException("refused"),
            _ => true, TimeSpan.FromSeconds(1), CancellationToken.None));
    }

    [Fact]
    public async Task AWriteThatRanOutOfBudgetIsStillSettledByLooking()
    {
        using var budget = new CancellationTokenSource();
        Item? stored = null;
        var result = await new Converge().Once<Item>("k",
            ct => { ct.ThrowIfCancellationRequested(); return Task.FromResult(stored); },
            ct => { stored = new Item("landed"); budget.Cancel(); ct.ThrowIfCancellationRequested(); return Task.FromResult(stored); },
            _ => false, TimeSpan.FromSeconds(1), budget.Token);

        Assert.Equal(ConvergeOutcome.Recovered, result.Outcome);
    }

    [Fact]
    public async Task CallersOfOneKeyTakeTurnsSoOnlyOneWrites()
    {
        var converge = new Converge();
        Item? stored = null;
        var writes = 0;

        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => converge.Once<Item>("same",
            _ => Task.FromResult(stored),
            async _ => { Interlocked.Increment(ref writes); await Task.Delay(20); return stored = new Item("one"); },
            _ => true, TimeSpan.FromSeconds(1), CancellationToken.None)));

        Assert.Equal(1, writes);
        Assert.All(results, r => Assert.Equal("one", r.Value.Id));
    }
}

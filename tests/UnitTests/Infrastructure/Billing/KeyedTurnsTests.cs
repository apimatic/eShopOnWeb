using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing;

public class KeyedTurnsTests
{
    [Fact]
    public async Task Callers_of_one_key_take_turns_and_the_key_is_released_afterwards()
    {
        var turns = new KeyedTurns();
        var inside = 0;
        var maxInside = 0;

        await Task.WhenAll(Enumerable.Range(0, 10).Select(async _ =>
        {
            using (await turns.AcquireAsync("k", CancellationToken.None))
            {
                var now = Interlocked.Increment(ref inside);
                maxInside = Math.Max(maxInside, now);
                await Task.Delay(5);
                Interlocked.Decrement(ref inside);
            }
        }));

        Assert.Equal(1, maxInside);
        Assert.Equal(0, turns.ActiveKeys);
    }

    [Fact]
    public async Task A_cancelled_wait_does_not_leave_the_key_behind()
    {
        var turns = new KeyedTurns();
        var held = await turns.AcquireAsync("k", CancellationToken.None);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(20));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => turns.AcquireAsync("k", cts.Token));
        held.Dispose();

        Assert.Equal(0, turns.ActiveKeys);
        using (await turns.AcquireAsync("k", CancellationToken.None)) { }
    }
}

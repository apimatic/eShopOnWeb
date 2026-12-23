using Microsoft.eShopWeb.ApplicationCore.Services;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services;

public class KeyedAsyncLockTests
{
    [Fact]
    public async Task SerializesHoldersOfTheSameKey()
    {
        var locks = new KeyedAsyncLock();
        var inside = 0;
        var maxInside = 0;

        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(async () =>
        {
            using (await locks.AcquireAsync("user"))
            {
                maxInside = Math.Max(maxInside, Interlocked.Increment(ref inside));
                await Task.Delay(2);
                Interlocked.Decrement(ref inside);
            }
        })));

        Assert.Equal(1, maxInside);
    }

    [Fact]
    public async Task DoesNotBlockDifferentKeys()
    {
        var locks = new KeyedAsyncLock();

        using (await locks.AcquireAsync("alice"))
        {
            var other = locks.AcquireAsync("bob");

            Assert.True(other.IsCompletedSuccessfully);
            (await other).Dispose();
        }
    }

    [Fact]
    public async Task ForgetsKeysOnceReleased()
    {
        var locks = new KeyedAsyncLock();

        var first = await locks.AcquireAsync("user");
        var waiting = locks.AcquireAsync("user");
        Assert.Equal(1, locks.ActiveKeyCount);

        first.Dispose();
        (await waiting).Dispose();

        Assert.Equal(0, locks.ActiveKeyCount);
    }

    [Fact]
    public async Task CancelledWaiterLeavesTheLockUsable()
    {
        var locks = new KeyedAsyncLock();
        var holder = await locks.AcquireAsync("user");
        using var cancellation = new CancellationTokenSource();

        var waiting = locks.AcquireAsync("user", cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);

        holder.Dispose();
        (await locks.AcquireAsync("user")).Dispose();
        Assert.Equal(0, locks.ActiveKeyCount);
    }

    [Fact]
    public async Task TryAcquireGivesUpAfterTheTimeoutAndLeavesTheLockUsable()
    {
        var locks = new KeyedAsyncLock();
        var holder = await locks.AcquireAsync("user");

        var second = await locks.TryAcquireAsync("user", TimeSpan.FromMilliseconds(30));

        Assert.Null(second);
        holder.Dispose();
        var third = await locks.TryAcquireAsync("user", TimeSpan.FromMilliseconds(30));
        Assert.NotNull(third);
        third.Dispose();
        Assert.Equal(0, locks.ActiveKeyCount);
    }

    [Fact]
    public async Task DisposingTwiceReleasesOnce()
    {
        var locks = new KeyedAsyncLock();
        var holder = await locks.AcquireAsync("user");

        holder.Dispose();
        holder.Dispose();

        (await locks.AcquireAsync("user")).Dispose();
        Assert.Equal(0, locks.ActiveKeyCount);
    }
}

using Microsoft.eShopWeb.ApplicationCore.Billing;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Billing;

public class KeyedAsyncLockTests
{
    [Fact]
    public async Task SerializesHoldersOfTheSameKey()
    {
        var locks = new KeyedAsyncLock();
        var first = await locks.AcquireAsync("a");

        var second = locks.AcquireAsync("A");
        Assert.False(second.IsCompleted);

        first.Dispose();
        (await second.WaitAsync(TimeSpan.FromSeconds(5))).Dispose();
    }

    [Fact]
    public async Task DoesNotBlockOtherKeys()
    {
        var locks = new KeyedAsyncLock();
        using var a = await locks.AcquireAsync("a");

        using var b = await locks.AcquireAsync("b").WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task CancelledWaiterDoesNotLeaveTheKeyLocked()
    {
        var locks = new KeyedAsyncLock();
        var first = await locks.AcquireAsync("a");
        using var cancellation = new CancellationTokenSource();

        var waiter = locks.AcquireAsync("a", cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter);

        first.Dispose();
        first.Dispose(); // releasing twice is harmless
        using var next = await locks.AcquireAsync("a").WaitAsync(TimeSpan.FromSeconds(5));
    }
}

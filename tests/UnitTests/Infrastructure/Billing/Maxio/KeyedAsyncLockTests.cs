using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing.Maxio;

public class KeyedAsyncLockTests
{
    [Fact]
    public async Task SerialisesHoldersOfTheSameKey()
    {
        var locks = new KeyedAsyncLock();
        var inside = 0;
        var maxInside = 0;

        await Task.WhenAll(Enumerable.Range(0, 25).Select(async _ =>
        {
            using (await locks.AcquireAsync("shopper"))
            {
                maxInside = Math.Max(maxInside, Interlocked.Increment(ref inside));
                await Task.Delay(1);
                Interlocked.Decrement(ref inside);
            }
        }));

        Assert.Equal(1, maxInside);
    }

    [Fact]
    public async Task DoesNotBlockOtherKeys()
    {
        var locks = new KeyedAsyncLock();

        using (await locks.AcquireAsync("first"))
        {
            var other = locks.AcquireAsync("second");

            Assert.True(other.IsCompletedSuccessfully);
            (await other).Dispose();
        }
    }

    [Fact]
    public async Task AWaiterThatGivesUpDoesNotBlockTheNextOne()
    {
        var locks = new KeyedAsyncLock();
        var holder = await locks.AcquireAsync("shopper");

        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(20));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => locks.AcquireAsync("shopper", cancellation.Token));

        holder.Dispose();
        holder.Dispose(); // releasing twice must not free the lock for two holders

        using (await locks.AcquireAsync("shopper"))
        {
            var second = locks.AcquireAsync("shopper");
            Assert.False(second.IsCompleted);
        }
    }
}

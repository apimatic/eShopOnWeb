#nullable enable
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests.Payments;

public class PaymentClaimStoreTests
{
    private static PaymentClaimStore NewStore(out DbContextOptions<CatalogContext> options)
    {
        options = new DbContextOptionsBuilder<CatalogContext>()
            .UseInMemoryDatabase("claims-" + Guid.NewGuid())
            .Options;
        return new PaymentClaimStore(options);
    }

    [Fact]
    public async Task SecondClaimOfTheSameKeyIsRefusedByTheStore()
    {
        var store = NewStore(out _);

        Assert.True(await store.TryClaimAsync("settle:1", TimeSpan.FromMinutes(5), CancellationToken.None));
        Assert.False(await store.TryClaimAsync("settle:1", TimeSpan.FromMinutes(5), CancellationToken.None));
        Assert.True(await store.TryClaimAsync("settle:2", TimeSpan.FromMinutes(5), CancellationToken.None));
    }

    [Fact]
    public async Task ReleasedClaimCanBeTakenAgain()
    {
        var store = NewStore(out _);
        await store.TryClaimAsync("pay:1", TimeSpan.FromMinutes(5), CancellationToken.None);

        await store.ReleaseAsync("pay:1", CancellationToken.None);

        Assert.True(await store.TryClaimAsync("pay:1", TimeSpan.FromMinutes(5), CancellationToken.None));
    }

    [Fact]
    public async Task ExpiredLeaseOfACrashedHolderCanBeTakenOver()
    {
        var store = NewStore(out _);
        Assert.True(await store.TryClaimAsync("refund:1", TimeSpan.FromMilliseconds(1), CancellationToken.None));
        await Task.Delay(20);

        Assert.True(await store.TryClaimAsync("refund:1", TimeSpan.FromMinutes(5), CancellationToken.None));
        Assert.False(await store.TryClaimAsync("refund:1", TimeSpan.FromMinutes(5), CancellationToken.None));
    }

    [Fact]
    public async Task OnlyOneOfManyConcurrentCallersGetsTheClaim()
    {
        var store = NewStore(out var options);

        var results = await Task.WhenAll(Enumerable.Range(0, 25)
            .Select(_ => Task.Run(() => store.TryClaimAsync("pay:7", TimeSpan.FromMinutes(5), CancellationToken.None))));

        Assert.Equal(1, results.Count(r => r));
        await using var db = new CatalogContext(options);
        Assert.Equal(1, await db.PaymentClaims.CountAsync());
    }
}

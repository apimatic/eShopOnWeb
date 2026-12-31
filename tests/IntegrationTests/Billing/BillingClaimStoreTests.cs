using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests.Billing;

public class BillingClaimStoreTests
{
    private readonly DbContextOptions<CatalogContext> _options =
        new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;

    private BillingClaimStore NewStore() => new(new CatalogContext(_options));

    private static BillingClaim NewClaim() => new(BillingClaimKind.Subscription, "user:plan:1", "user", DateTimeOffset.UtcNow);

    [Fact]
    public async Task OnlyOneOfManyConcurrentClaimsSucceeds()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 50).Select(_ => Task.Run(() => NewStore().TryAddAsync(NewClaim(), default))));

        Assert.Equal(1, results.Count(added => added));
    }

    [Fact]
    public async Task RejectedClaimDoesNotDisturbLaterReadsFromTheSameStore()
    {
        var winner = NewStore();
        var winnersClaim = NewClaim();
        await winner.TryAddAsync(winnersClaim, default);
        var loser = NewStore();
        Assert.False(await loser.TryAddAsync(NewClaim(), default));
        Assert.Equal(BillingClaimStatus.Pending, (await loser.FindAsync(winnersClaim.Id, default))!.Status);

        winnersClaim.Complete(42, DateTimeOffset.UtcNow);
        Assert.True(await winner.TryUpdateAsync(winnersClaim, default));

        Assert.Equal(42, (await loser.FindAsync(winnersClaim.Id, default))!.ProviderId);
    }

    [Fact]
    public async Task OnlyOneOfTwoTakeOversSucceeds()
    {
        var claim = NewClaim();
        await NewStore().TryAddAsync(claim, default);
        BillingClaimStore first = NewStore(), second = NewStore();
        var seenByFirst = await first.FindAsync(claim.Id, default);
        var seenBySecond = await second.FindAsync(claim.Id, default);

        seenByFirst!.TakeOver(DateTimeOffset.UtcNow);
        seenBySecond!.TakeOver(DateTimeOffset.UtcNow);

        Assert.True(await first.TryUpdateAsync(seenByFirst, default));
        Assert.False(await second.TryUpdateAsync(seenBySecond, default));
        Assert.False(await second.TryRemoveAsync(seenBySecond, default));
    }

    [Fact]
    public async Task RemovedClaimCanBeMadeAgain()
    {
        var store = NewStore();
        var claim = NewClaim();
        await store.TryAddAsync(claim, default);

        Assert.True(await store.TryRemoveAsync(claim, default));
        Assert.True(await store.TryAddAsync(NewClaim(), default));
    }
}

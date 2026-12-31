using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests.Billing;

public class EfBillingClaimStoreTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    private readonly DbContextOptions<CatalogContext> _dbOptions = new DbContextOptionsBuilder<CatalogContext>()
        .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
        .Options;

    [Fact]
    public async Task GrantsClaimToOneOfManySimultaneousRequests()
    {
        var claims = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ =>
            Task.Run(() => NewStore().TryClaimAsync("ref", BillingClaimKind.Customer, Now))));

        Assert.Single(claims, c => c is not null);
    }

    [Fact]
    public async Task ReleasedClaimCanBeClaimedAgain()
    {
        var store = NewStore();
        var claim = await store.TryClaimAsync("ref", BillingClaimKind.Customer, Now);

        Assert.True(await store.ReleaseAsync(claim!));
        Assert.NotNull(await store.TryClaimAsync("ref", BillingClaimKind.Customer, Now));
    }

    [Fact]
    public async Task OnlyOneRequestTakesOverAbandonedClaim()
    {
        await NewStore().TryClaimAsync("ref", BillingClaimKind.Customer, Now);
        var (first, second) = (NewStore(), NewStore());
        var (seenByFirst, seenBySecond) = (await first.FindAsync("ref"), await second.FindAsync("ref"));

        Assert.True(await first.TryTakeOverAsync(seenByFirst!, Now.AddMinutes(1)));
        Assert.False(await second.TryTakeOverAsync(seenBySecond!, Now.AddMinutes(1)));
        Assert.False(await second.ReleaseAsync(seenBySecond!));
    }

    [Fact]
    public async Task ListsUnknownAndAbandonedClaimsOnly()
    {
        var store = NewStore();
        await store.TryClaimAsync("abandoned", BillingClaimKind.Customer, Now.AddMinutes(-1));
        await store.TryClaimAsync("in-progress", BillingClaimKind.Customer, Now.AddMinutes(1));
        await store.MarkUnknownAsync((await store.TryClaimAsync("unknown", BillingClaimKind.Customer, Now.AddMinutes(1)))!);
        await store.CompleteAsync((await store.TryClaimAsync("completed", BillingClaimKind.Customer, Now.AddMinutes(-1)))!, 1);

        var unsettled = await store.ListUnsettledAsync(Now, 10, default);

        Assert.Equal(new[] { "abandoned", "unknown" }, unsettled.Select(c => c.Reference));
    }

    private EfBillingClaimStore NewStore() => new(new CatalogContext(_dbOptions));
}

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests.Repositories.BillingClaimStoreTests;

/// <summary>
/// Pins the behaviour the duplicate-prevention design relies on, against the provider the app actually
/// runs on here (EF Core in-memory): two callers, each on their OWN DbContext, competing for one claim.
/// </summary>
public class BillingClaimStoreTests
{
    private readonly DbContextOptions<CatalogContext> _dbOptions = new DbContextOptionsBuilder<CatalogContext>()
        .UseInMemoryDatabase(databaseName: "BillingClaims-" + Guid.NewGuid())
        .Options;

    private static readonly DateTimeOffset Now = new(2026, 1, 15, 10, 0, 0, TimeSpan.Zero);

    private EfBillingClaimStore NewStore() => new(new CatalogContext(_dbOptions));

    private static BillingClaim NewClaim(string reference = "eshop-sub-1") =>
        BillingClaim.ForSubscription(reference, "buyer@example.com", "plan-a", Now);

    [Fact]
    public async Task InMemoryProviderRaisesArgumentExceptionForADuplicatePrimaryKey()
    {
        // The exact exception EfBillingClaimStore.TryClaimAsync has to treat as "claim refused".
        using var first = new CatalogContext(_dbOptions);
        using var second = new CatalogContext(_dbOptions);
        first.BillingClaims.Add(NewClaim());
        await first.SaveChangesAsync();

        second.BillingClaims.Add(NewClaim());
        var ex = await Record.ExceptionAsync(() => second.SaveChangesAsync());

        Assert.IsType<ArgumentException>(ex);
    }

    [Fact]
    public async Task SecondClaimForTheSameReferenceIsRefused()
    {
        Assert.True(await NewStore().TryClaimAsync(NewClaim(), CancellationToken.None));

        Assert.False(await NewStore().TryClaimAsync(NewClaim(), CancellationToken.None));

        using var db = new CatalogContext(_dbOptions);
        Assert.Equal(1, await db.BillingClaims.CountAsync());
    }

    [Fact]
    public async Task OnlyOneOfManyConcurrentClaimsWins()
    {
        var attempts = await Task.WhenAll(Enumerable.Range(0, 20)
            .Select(_ => Task.Run(() => NewStore().TryClaimAsync(NewClaim(), CancellationToken.None))));

        Assert.Equal(1, attempts.Count(won => won));
    }

    [Fact]
    public async Task ARefusedClaimLeavesTheContextUsable()
    {
        await NewStore().TryClaimAsync(NewClaim(), CancellationToken.None);
        var store = NewStore();

        Assert.False(await store.TryClaimAsync(NewClaim(), CancellationToken.None));

        // The refused entity must not linger in the unit of work and fail the next save.
        Assert.True(await store.TryClaimAsync(NewClaim("eshop-sub-2"), CancellationToken.None));
    }

    [Fact]
    public async Task ClaimCanBeTakenAgainAfterRelease()
    {
        var claim = NewClaim();
        await NewStore().TryClaimAsync(claim, CancellationToken.None);

        await NewStore().ReleaseAsync(claim, CancellationToken.None);

        Assert.Null(await NewStore().FindAsync(claim.Reference, CancellationToken.None));
        Assert.True(await NewStore().TryClaimAsync(NewClaim(), CancellationToken.None));
    }

    [Fact]
    public async Task CompleteIsPersisted()
    {
        var claim = NewClaim();
        await NewStore().TryClaimAsync(claim, CancellationToken.None);

        var updated = await NewStore().TryUpdateAsync(claim, c => c.Complete(4711, Now), CancellationToken.None);

        var stored = await NewStore().FindAsync(claim.Reference, CancellationToken.None);
        Assert.True(updated);
        Assert.Equal(BillingClaimState.Completed, stored!.State);
        Assert.Equal(4711, stored.ProviderId);
    }

    [Fact]
    public async Task OnlyOneCallerCanTakeOverAnAbandonedClaim()
    {
        await NewStore().TryClaimAsync(NewClaim(), CancellationToken.None);
        var seenByFirst = await NewStore().FindAsync("eshop-sub-1", CancellationToken.None);
        var seenBySecond = await NewStore().FindAsync("eshop-sub-1", CancellationToken.None);

        var firstWon = await NewStore().TryUpdateAsync(seenByFirst!, c => c.TakeOver(Now.AddMinutes(5)), CancellationToken.None);
        var secondWon = await NewStore().TryUpdateAsync(seenBySecond!, c => c.TakeOver(Now.AddMinutes(5)), CancellationToken.None);

        Assert.True(firstWon);
        Assert.False(secondWon); // refused by the claim token, which the first take-over rotated
    }

    [Fact]
    public async Task ReleaseDoesNotDeleteAClaimThatWasTakenOver()
    {
        var original = NewClaim();
        await NewStore().TryClaimAsync(original, CancellationToken.None);
        var stale = await NewStore().FindAsync(original.Reference, CancellationToken.None);
        var takenOver = await NewStore().FindAsync(original.Reference, CancellationToken.None);
        await NewStore().TryUpdateAsync(takenOver!, c => c.TakeOver(Now.AddMinutes(5)), CancellationToken.None);

        await NewStore().ReleaseAsync(stale!, CancellationToken.None);

        Assert.NotNull(await NewStore().FindAsync(original.Reference, CancellationToken.None));
    }
}

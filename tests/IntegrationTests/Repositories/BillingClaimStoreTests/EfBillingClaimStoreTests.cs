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
/// Pins the two refusals the subscription flow depends on, against the in-memory provider the app runs
/// on locally: a second insert of the same key, and a write based on a stale read.
/// </summary>
public class EfBillingClaimStoreTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 23, 10, 0, 0, TimeSpan.Zero);

    private readonly EfBillingClaimStore _store;
    private readonly DbContextOptions<CatalogContext> _options;

    public EfBillingClaimStoreTests()
    {
        _options = new DbContextOptionsBuilder<CatalogContext>()
            .UseInMemoryDatabase("BillingClaims-" + Guid.NewGuid().ToString("N"))
            .Options;
        _store = new EfBillingClaimStore(_options);
    }

    private static BillingClaim NewSubscriptionClaim() =>
        BillingClaim.ForSubscription("buyer@example.com", "eshop-abc-pro", "pro", Now);

    [Fact]
    public async Task TheFirstClaimForAKeyIsAccepted()
    {
        Assert.True(await _store.TryAddAsync(NewSubscriptionClaim(), CancellationToken.None));

        var stored = await _store.FindAsync("subscription:eshop-abc-pro", CancellationToken.None);
        Assert.NotNull(stored);
        Assert.Equal(BillingClaimStatus.Pending, stored.Status);
        Assert.Equal("buyer@example.com", stored.BuyerId);
        Assert.Equal("pro", stored.ProductHandle);
    }

    [Fact]
    public async Task ASecondClaimForTheSameKeyIsRefusedByTheStore()
    {
        Assert.True(await _store.TryAddAsync(NewSubscriptionClaim(), CancellationToken.None));

        Assert.False(await _store.TryAddAsync(NewSubscriptionClaim(), CancellationToken.None));

        await using var db = new CatalogContext(_options);
        Assert.Equal(1, await db.BillingClaims.CountAsync());
    }

    [Fact]
    public async Task OfManyConcurrentClaimsForOneKeyExactlyOneWins()
    {
        var attempts = await Task.WhenAll(Enumerable.Range(0, 20)
            .Select(_ => Task.Run(() => _store.TryAddAsync(NewSubscriptionClaim(), CancellationToken.None))));

        Assert.Equal(1, attempts.Count(won => won));
    }

    [Fact]
    public async Task CustomerAndSubscriptionClaimsDoNotCollide()
    {
        Assert.True(await _store.TryAddAsync(BillingClaim.ForCustomer("buyer@example.com", "eshop-abc", Now), CancellationToken.None));
        Assert.True(await _store.TryAddAsync(BillingClaim.ForSubscription("buyer@example.com", "eshop-abc", "pro", Now), CancellationToken.None));
    }

    [Fact]
    public async Task ARefusedClaimDoesNotPoisonLaterWrites()
    {
        Assert.True(await _store.TryAddAsync(NewSubscriptionClaim(), CancellationToken.None));
        Assert.False(await _store.TryAddAsync(NewSubscriptionClaim(), CancellationToken.None));

        Assert.True(await _store.TryAddAsync(BillingClaim.ForCustomer("buyer@example.com", "eshop-abc", Now), CancellationToken.None));
    }

    [Fact]
    public async Task CompletingAClaimRecordsTheProviderId()
    {
        var claim = NewSubscriptionClaim();
        await _store.TryAddAsync(claim, CancellationToken.None);

        claim.Complete(4242, Now.AddSeconds(2));
        Assert.True(await _store.TryUpdateAsync(claim, CancellationToken.None));

        var stored = await _store.FindAsync(claim.Id, CancellationToken.None);
        Assert.Equal(BillingClaimStatus.Completed, stored!.Status);
        Assert.Equal(4242, stored.ProviderId);
    }

    [Fact]
    public async Task AnUpdateBasedOnAStaleReadIsRefused()
    {
        await _store.TryAddAsync(NewSubscriptionClaim(), CancellationToken.None);
        var first = await _store.FindAsync("subscription:eshop-abc-pro", CancellationToken.None);
        var second = await _store.FindAsync("subscription:eshop-abc-pro", CancellationToken.None);

        first!.Complete(1, Now);
        Assert.True(await _store.TryUpdateAsync(first, CancellationToken.None));

        second!.MarkUnknown(Now);
        Assert.False(await _store.TryUpdateAsync(second, CancellationToken.None));

        var stored = await _store.FindAsync("subscription:eshop-abc-pro", CancellationToken.None);
        Assert.Equal(BillingClaimStatus.Completed, stored!.Status);
    }

    [Fact]
    public async Task ADeleteBasedOnAStaleReadIsRefused()
    {
        await _store.TryAddAsync(NewSubscriptionClaim(), CancellationToken.None);
        var stale = await _store.FindAsync("subscription:eshop-abc-pro", CancellationToken.None);
        var current = await _store.FindAsync("subscription:eshop-abc-pro", CancellationToken.None);
        current!.Complete(1, Now);
        await _store.TryUpdateAsync(current, CancellationToken.None);

        Assert.False(await _store.TryDeleteAsync(stale!, CancellationToken.None));

        Assert.NotNull(await _store.FindAsync("subscription:eshop-abc-pro", CancellationToken.None));
    }

    [Fact]
    public async Task AReleasedClaimCanBeClaimedAgain()
    {
        var claim = NewSubscriptionClaim();
        await _store.TryAddAsync(claim, CancellationToken.None);

        Assert.True(await _store.TryDeleteAsync(claim, CancellationToken.None));
        Assert.False(await _store.TryDeleteAsync(claim, CancellationToken.None));

        Assert.True(await _store.TryAddAsync(NewSubscriptionClaim(), CancellationToken.None));
    }
}

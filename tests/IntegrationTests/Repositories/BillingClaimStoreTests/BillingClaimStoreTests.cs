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
/// Proves the duplicate-claim refusal the subscribe flow relies on is enforced by the store itself
/// (the in-memory provider the app runs on here), across separate DbContext instances — i.e. across requests.
/// </summary>
public class BillingClaimStoreTests
{
    private readonly DbContextOptions<CatalogContext> _options = new DbContextOptionsBuilder<CatalogContext>()
        .UseInMemoryDatabase(databaseName: "BillingClaims-" + Guid.NewGuid())
        .Options;

    private BillingClaimStore NewStore() => new(new CatalogContext(_options));

    [Fact]
    public async Task SecondClaimForSameKeyIsRefusedByTheStore()
    {
        var now = DateTimeOffset.UtcNow;

        var first = await NewStore().TryAddAsync(SubscriptionEnrollment.Claim("eshop-user", "eshop-pro", 1, now), CancellationToken.None);
        var second = await NewStore().TryAddAsync(SubscriptionEnrollment.Claim("eshop-user", "eshop-pro", 1, now), CancellationToken.None);

        Assert.True(first);
        Assert.False(second);
    }

    [Fact]
    public async Task ConcurrentClaimsAdmitExactlyOne()
    {
        var now = DateTimeOffset.UtcNow;
        var attempts = Enumerable.Range(0, 20).Select(_ => Task.Run(() =>
            NewStore().TryAddAsync(BillingCustomerLink.Claim("eshop-race", "race@example.com", now), CancellationToken.None)));

        var results = await Task.WhenAll(attempts);

        Assert.Equal(1, results.Count(r => r));
    }

    [Fact]
    public async Task RefusedClaimLeavesTheContextUsable()
    {
        var now = DateTimeOffset.UtcNow;
        var store = NewStore();
        Assert.True(await store.TryAddAsync(BillingCustomerLink.Claim("eshop-a", "a@example.com", now), CancellationToken.None));
        Assert.False(await store.TryAddAsync(BillingCustomerLink.Claim("eshop-a", "a@example.com", now), CancellationToken.None));

        Assert.True(await store.TryAddAsync(BillingCustomerLink.Claim("eshop-b", "b@example.com", now), CancellationToken.None));
    }

    [Fact]
    public async Task RacingTakeoversOfTheSameClaimAdmitExactlyOne()
    {
        var now = DateTimeOffset.UtcNow;
        await NewStore().TryAddAsync(SubscriptionEnrollment.Claim("eshop-user", "eshop-pro", 1, now), CancellationToken.None);

        var readByA = await NewStore().FindAsync<SubscriptionEnrollment>("eshop-user", CancellationToken.None);
        var readByB = await NewStore().FindAsync<SubscriptionEnrollment>("eshop-user", CancellationToken.None);

        var a = await NewStore().TryUpdateAsync(readByA!, e => e.Restart("basic-plan", 1, now), CancellationToken.None);
        var b = await NewStore().TryUpdateAsync(readByB!, e => e.Restart("basic-plan", 1, now), CancellationToken.None);

        Assert.True(a);
        Assert.False(b);
    }

    [Fact]
    public async Task ReleaseOfAChangedClaimIsRefused()
    {
        var now = DateTimeOffset.UtcNow;
        await NewStore().TryAddAsync(SubscriptionEnrollment.Claim("eshop-user", "eshop-pro", 1, now), CancellationToken.None);
        var stale = await NewStore().FindAsync<SubscriptionEnrollment>("eshop-user", CancellationToken.None);
        var current = await NewStore().FindAsync<SubscriptionEnrollment>("eshop-user", CancellationToken.None);
        await NewStore().TryUpdateAsync(current!, e => e.Confirm(42, "eshop-pro", e.SubscriptionReference, now), CancellationToken.None);

        Assert.False(await NewStore().TryRemoveAsync(stale!, CancellationToken.None));
        Assert.True(await NewStore().TryRemoveAsync(
            (await NewStore().FindAsync<SubscriptionEnrollment>("eshop-user", CancellationToken.None))!, CancellationToken.None));
        Assert.Null(await NewStore().FindAsync<SubscriptionEnrollment>("eshop-user", CancellationToken.None));
    }
}

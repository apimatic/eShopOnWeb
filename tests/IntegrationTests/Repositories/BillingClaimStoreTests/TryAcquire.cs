using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests.Repositories.BillingClaimStoreTests;

/// <summary>
/// Pins the duplicate-claim refusal on the store the app actually runs on (EF Core in-memory): a second insert of
/// the same claim key from another context/request must be refused by the store, never let through.
/// </summary>
public class TryAcquire
{
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);
    private readonly string _databaseName = "BillingClaims-" + Guid.NewGuid();
    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));

    private EfBillingClaimStore NewStore() => new(NewContext(), _clock);

    private CatalogContext NewContext() => new(new DbContextOptionsBuilder<CatalogContext>()
        .UseInMemoryDatabase(_databaseName)
        .Options);

    [Fact]
    public async Task SecondClaimFromAnotherRequestIsRefused()
    {
        var first = await NewStore().TryAcquireAsync("subscription:u:p", "u", BillingClaimKinds.Subscription, "ref", Lease, CancellationToken.None);
        var second = await NewStore().TryAcquireAsync("subscription:u:p", "u", BillingClaimKinds.Subscription, "ref", Lease, CancellationToken.None);

        Assert.Equal(ClaimAcquisitionStatus.Acquired, first.Status);
        Assert.Equal(ClaimAcquisitionStatus.InProgress, second.Status);
    }

    [Fact]
    public async Task InMemoryProviderRefusesDuplicateKeyWithArgumentException()
    {
        var now = _clock.GetUtcNow();
        var a = NewContext();
        a.BillingClaims.Add(new BillingClaim("k", "u", BillingClaimKinds.Customer, "ref", now));
        await a.SaveChangesAsync();

        var b = NewContext();
        b.BillingClaims.Add(new BillingClaim("k", "u", BillingClaimKinds.Customer, "ref", now));
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => b.SaveChangesAsync());

        // EfBillingClaimStore.IsDuplicateKey recognises exactly this shape (and DbUpdateException on SQL Server).
        Assert.IsType<ArgumentException>(ex);
        Assert.Contains("same key", ex.Message);
    }

    [Fact]
    public async Task ConcurrentClaimsAdmitExactlyOne()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() =>
            NewStore().TryAcquireAsync("customer:u", "u", BillingClaimKinds.Customer, "ref", Lease, CancellationToken.None))));

        Assert.Single(results, r => r.Status == ClaimAcquisitionStatus.Acquired);
        Assert.All(results.Where(r => r.Status != ClaimAcquisitionStatus.Acquired),
            r => Assert.Equal(ClaimAcquisitionStatus.InProgress, r.Status));
    }

    [Fact]
    public async Task CompletedClaimIsReportedWithItsExternalId()
    {
        var store = NewStore();
        var claim = (await store.TryAcquireAsync("customer:u", "u", BillingClaimKinds.Customer, "ref", Lease, CancellationToken.None)).Claim;
        await store.CompleteAsync(claim, 42, CancellationToken.None);

        var again = await NewStore().TryAcquireAsync("customer:u", "u", BillingClaimKinds.Customer, "ref", Lease, CancellationToken.None);

        Assert.Equal(ClaimAcquisitionStatus.AlreadyCompleted, again.Status);
        Assert.Equal(42, again.Claim.ExternalId);
    }

    [Fact]
    public async Task UnknownClaimIsTakenOverByExactlyOneCaller()
    {
        var store = NewStore();
        var claim = (await store.TryAcquireAsync("customer:u", "u", BillingClaimKinds.Customer, "ref", Lease, CancellationToken.None)).Claim;
        await store.MarkUnknownAsync(claim, CancellationToken.None);

        var unknown = await NewStore().ListUnknownAsync("u", CancellationToken.None);
        Assert.Single(unknown);

        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Task.Run(() =>
            NewStore().TryAcquireAsync("customer:u", "u", BillingClaimKinds.Customer, "ref", Lease, CancellationToken.None))));

        Assert.Single(results, r => r.Status == ClaimAcquisitionStatus.Acquired);
    }

    [Fact]
    public async Task AbandonedClaimExpiresAfterLease()
    {
        await NewStore().TryAcquireAsync("customer:u", "u", BillingClaimKinds.Customer, "ref", Lease, CancellationToken.None);

        var withinLease = await NewStore().TryAcquireAsync("customer:u", "u", BillingClaimKinds.Customer, "ref", Lease, CancellationToken.None);
        _clock.Advance(Lease + TimeSpan.FromSeconds(1));
        var afterLease = await NewStore().TryAcquireAsync("customer:u", "u", BillingClaimKinds.Customer, "ref", Lease, CancellationToken.None);

        Assert.Equal(ClaimAcquisitionStatus.InProgress, withinLease.Status);
        Assert.Equal(ClaimAcquisitionStatus.Acquired, afterLease.Status);
    }

    [Fact]
    public async Task ReleasedClaimCanBeAcquiredAgain()
    {
        var store = NewStore();
        var claim = (await store.TryAcquireAsync("customer:u", "u", BillingClaimKinds.Customer, "ref", Lease, CancellationToken.None)).Claim;
        await store.ReleaseAsync(claim, CancellationToken.None);

        var again = await NewStore().TryAcquireAsync("customer:u", "u", BillingClaimKinds.Customer, "ref", Lease, CancellationToken.None);

        Assert.Equal(ClaimAcquisitionStatus.Acquired, again.Status);
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now;
        public ManualClock(DateTimeOffset now) => _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }
}

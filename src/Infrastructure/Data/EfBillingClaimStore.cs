using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>
/// Stores billing claims in <see cref="CatalogContext"/>. Every call uses its own context, so that a
/// refused insert never leaves tracked entities behind on the request's context.
/// </summary>
public class EfBillingClaimStore : IBillingClaimStore
{
    /// <summary>An owner that has not settled within this time is presumed dead. Far above any request budget.</summary>
    private static readonly TimeSpan AbandonedAfter = TimeSpan.FromMinutes(2);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TimeProvider _clock;

    public EfBillingClaimStore(IServiceScopeFactory scopeFactory, TimeProvider clock)
    {
        _scopeFactory = scopeFactory;
        _clock = clock;
    }

    public async Task<BillingClaimLease?> TryAcquireAsync(string key, CancellationToken cancellationToken = default)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var now = _clock.GetUtcNow();

        var claim = await db.BillingClaims.SingleOrDefaultAsync(c => c.Key == key, cancellationToken);
        BillingClaimStatus? previousStatus = claim?.Status;
        DateTimeOffset? previousUpdatedAt = claim?.UpdatedAt;

        if (claim is null)
        {
            claim = new BillingClaim(key, now);
            db.BillingClaims.Add(claim);
        }
        else if (claim.Status == BillingClaimStatus.InProgress && now - claim.UpdatedAt < AbandonedAfter)
        {
            return null;
        }
        else
        {
            claim.Reacquire(now);
        }

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Someone else re-claimed the row between our read and our write.
            return null;
        }
        catch (Exception ex) when (previousStatus is null && ex is DbUpdateException or ArgumentException)
        {
            // A second insert of the same key: DbUpdateException on a relational store,
            // ArgumentException on the in-memory one. Anything else is a real store failure.
            if (await ExistsAsync(key, cancellationToken))
            {
                return null;
            }
            throw;
        }

        return new BillingClaimLease(key, claim.Version, previousStatus, previousUpdatedAt);
    }

    public Task RecordReferenceAsync(BillingClaimLease lease, string reference, CancellationToken cancellationToken = default) =>
        UpdateOwnedAsync(lease, (_, claim) => claim.RecordReference(reference), cancellationToken);

    public Task SettleAsync(BillingClaimLease lease, BillingClaimStatus status, DateTimeOffset? at = null, CancellationToken cancellationToken = default) =>
        UpdateOwnedAsync(lease, (_, claim) => claim.Settle(status, at ?? _clock.GetUtcNow()), cancellationToken);

    public Task ReleaseAsync(BillingClaimLease lease, CancellationToken cancellationToken = default) =>
        UpdateOwnedAsync(lease, (db, claim) => db.BillingClaims.Remove(claim), cancellationToken);

    private async Task UpdateOwnedAsync(BillingClaimLease lease, Action<CatalogContext, BillingClaim> change,
        CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();

        var claim = await db.BillingClaims.SingleOrDefaultAsync(c => c.Key == lease.Key, cancellationToken);
        if (claim is null || claim.Version != lease.Version)
        {
            // The claim was presumed abandoned and taken over; it is no longer ours to change.
            return;
        }

        change(db, claim);

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Taken over between the read and the write.
        }
    }

    private async Task<bool> ExistsAsync(string key, CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        return await db.BillingClaims.AsNoTracking().AnyAsync(c => c.Key == key, cancellationToken);
    }
}

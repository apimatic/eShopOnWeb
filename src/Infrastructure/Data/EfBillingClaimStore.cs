using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>
/// <see cref="IBillingClaimStore"/> on the application's own <see cref="CatalogContext"/>. The claim's primary
/// key is the refusal: a second insert of the same key fails in the store (SQL Server: <see cref="DbUpdateException"/>;
/// EF in-memory provider: <see cref="ArgumentException"/> "same key has already been added"), which is caught here.
/// </summary>
public class EfBillingClaimStore : IBillingClaimStore
{
    private readonly CatalogContext _db;
    private readonly TimeProvider _clock;

    public EfBillingClaimStore(CatalogContext db, TimeProvider clock)
    {
        _db = db;
        _clock = clock;
    }

    public async Task<ClaimAcquisition> TryAcquireAsync(string key, string userKey, string kind, string reference, TimeSpan lease, CancellationToken cancellationToken)
    {
        var claim = new BillingClaim(key, userKey, kind, reference, _clock.GetUtcNow());
        _db.BillingClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            return new ClaimAcquisition(ClaimAcquisitionStatus.Acquired, claim);
        }
        catch (Exception ex) when (IsDuplicateKey(ex))
        {
            // The store refused the second claim. Inspect the one that won.
            _db.Entry(claim).State = EntityState.Detached;
        }

        var existing = await _db.BillingClaims.SingleOrDefaultAsync(c => c.Id == key, cancellationToken);
        if (existing is null)
        {
            // The winner released its claim between our insert and this read: the write is free to retry later.
            return new ClaimAcquisition(ClaimAcquisitionStatus.InProgress, claim);
        }

        if (existing.State == BillingClaimState.Completed)
        {
            return new ClaimAcquisition(ClaimAcquisitionStatus.AlreadyCompleted, existing);
        }

        var now = _clock.GetUtcNow();
        var takeOver = existing.State == BillingClaimState.Unknown || now - existing.UpdatedAt > lease;
        if (!takeOver)
        {
            return new ClaimAcquisition(ClaimAcquisitionStatus.InProgress, existing);
        }

        // Unknown or abandoned claim: take it over. The Version concurrency token makes exactly one taker win.
        var wasUnknown = existing.State == BillingClaimState.Unknown;
        existing.Reclaim(now);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            return new ClaimAcquisition(ClaimAcquisitionStatus.Acquired, existing, TookOverUnknown: wasUnknown);
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.Entry(existing).State = EntityState.Detached;
            return new ClaimAcquisition(ClaimAcquisitionStatus.InProgress, existing);
        }
    }

    public Task<BillingClaim?> FindAsync(string key, CancellationToken cancellationToken) =>
        _db.BillingClaims.AsNoTracking().SingleOrDefaultAsync(c => c.Id == key, cancellationToken);

    public async Task<IReadOnlyList<BillingClaim>> ListUnknownAsync(string userKey, CancellationToken cancellationToken) =>
        await _db.BillingClaims
            .Where(c => c.UserKey == userKey && c.State == BillingClaimState.Unknown)
            .ToListAsync(cancellationToken);

    public async Task CompleteAsync(BillingClaim claim, int externalId, CancellationToken cancellationToken)
    {
        Attach(claim); // before mutating, so the concurrency check runs against the version we hold
        claim.Complete(externalId, _clock.GetUtcNow());
        await _db.SaveChangesAsync(cancellationToken);
    }

    public async Task MarkUnknownAsync(BillingClaim claim, CancellationToken cancellationToken)
    {
        Attach(claim);
        claim.MarkUnknown(_clock.GetUtcNow());
        await _db.SaveChangesAsync(cancellationToken);
    }

    public async Task ReleaseAsync(BillingClaim claim, CancellationToken cancellationToken)
    {
        Attach(claim);
        _db.BillingClaims.Remove(claim);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Already released or taken over by another request; nothing of ours left to release.
            _db.Entry(claim).State = EntityState.Detached;
        }
    }

    private void Attach(BillingClaim claim)
    {
        if (_db.Entry(claim).State == EntityState.Detached)
        {
            _db.BillingClaims.Attach(claim);
        }
    }

    internal static bool IsDuplicateKey(Exception ex) => ex switch
    {
        // Relational providers (SQL Server): PK violation surfaces as DbUpdateException (but never a concurrency one).
        DbUpdateConcurrencyException => false,
        DbUpdateException => true,
        // EF Core in-memory provider: InMemoryTable.Create throws ArgumentException for an existing key.
        ArgumentException arg => arg.Message.Contains("same key", StringComparison.OrdinalIgnoreCase),
        _ => false,
    };
}

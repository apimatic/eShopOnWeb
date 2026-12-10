using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>
/// Operation claims kept in the catalog database. The claim key is the table's primary key, so the database (and
/// the in-memory provider) refuses a second insert of the same claim — that refusal is the duplicate guard.
/// </summary>
public sealed class OperationClaimStore : IOperationClaimStore
{
    private readonly CatalogContext _db;
    private readonly TimeProvider _clock;

    public OperationClaimStore(CatalogContext db, TimeProvider clock)
    {
        _db = db;
        _clock = clock;
    }

    public async Task<ClaimAttempt> TryClaimAsync(OperationClaim claim, CancellationToken cancellationToken)
    {
        var tracked = _db.OperationClaims.Local.FirstOrDefault(c => c.Key == claim.Key);
        if (tracked is not null)
        {
            await _db.Entry(tracked).ReloadAsync(cancellationToken);
            if (_db.Entry(tracked).State != EntityState.Detached)
                return new ClaimAttempt(false, tracked);
        }

        var entry = _db.OperationClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            return new ClaimAttempt(true, claim);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            // The store refused the insert. Confirm it was because the claim exists (and not some other fault).
            entry.State = EntityState.Detached;
            var existing = await _db.OperationClaims.FirstOrDefaultAsync(c => c.Key == claim.Key, cancellationToken);
            if (existing is null)
                throw;
            return new ClaimAttempt(false, existing);
        }
    }

    public async Task<bool> TryTakeOverAsync(OperationClaim claim, CancellationToken cancellationToken)
    {
        claim.Resume(_clock.GetUtcNow());
        try
        {
            // Version is a concurrency token: if another request took the claim over first, this update matches no row.
            await _db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            return false;
        }
    }

    public async Task CompleteAsync(OperationClaim claim, string? resultReference, CancellationToken cancellationToken)
    {
        claim.Complete(resultReference, _clock.GetUtcNow());
        await SaveAsync(claim, cancellationToken);
    }

    public async Task MarkUnknownAsync(OperationClaim claim, CancellationToken cancellationToken)
    {
        claim.MarkUnknown(_clock.GetUtcNow());
        await SaveAsync(claim, cancellationToken);
    }

    public async Task ReleaseAsync(OperationClaim claim, CancellationToken cancellationToken)
    {
        if (_db.Entry(claim).State == EntityState.Detached)
            _db.OperationClaims.Attach(claim);
        _db.OperationClaims.Remove(claim);
        await _db.SaveChangesAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<OperationClaim>> ListByScopeAsync(string scope, CancellationToken cancellationToken) =>
        await _db.OperationClaims.AsNoTracking().Where(c => c.Scope == scope).ToListAsync(cancellationToken);

    private async Task SaveAsync(OperationClaim claim, CancellationToken cancellationToken)
    {
        if (_db.Entry(claim).State == EntityState.Detached)
            _db.OperationClaims.Update(claim);
        await _db.SaveChangesAsync(cancellationToken);
    }
}

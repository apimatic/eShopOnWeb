using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.ClaimAggregate;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>
/// Claims stored in <see cref="CatalogContext"/> (the same store as orders). The claim key is the table's
/// primary key: the database — and the EF in-memory provider — refuses a second insert of the same key, which
/// is what turns a concurrent duplicate into <see cref="ClaimAcquisition.Busy"/>.
/// </summary>
public class EfOperationClaimStore : IOperationClaimStore
{
    /// <summary>An in-progress claim older than this is treated as abandoned (its process died) and may be taken over.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(3);

    private readonly CatalogContext _db;
    private readonly TimeProvider _time;

    public EfOperationClaimStore(CatalogContext db, TimeProvider time)
    {
        _db = db;
        _time = time;
    }

    public async Task<ClaimResult> TryAcquireAsync(string key, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var tracked = _db.OperationClaims.Local.FirstOrDefault(c => c.Key == key);
            if (tracked is null)
            {
                var claim = new OperationClaim(key, _time.GetUtcNow());
                _db.OperationClaims.Add(claim);
                try
                {
                    await _db.SaveChangesAsync(cancellationToken);
                    return new ClaimResult(ClaimAcquisition.Acquired, null);
                }
                catch (Exception ex) when (MayBeDuplicateKey(ex))
                {
                    _db.Entry(claim).State = EntityState.Detached;
                    // Provider-agnostic: the insert was refused as a duplicate exactly when the key now exists.
                    if (!await _db.OperationClaims.AsNoTracking().AnyAsync(c => c.Key == key, cancellationToken)) throw;
                }
            }

            var existing = tracked ?? await _db.OperationClaims.FirstOrDefaultAsync(c => c.Key == key, cancellationToken);
            if (existing is null) continue; // released in between: try to insert again
            await _db.Entry(existing).ReloadAsync(cancellationToken);
            if (_db.Entry(existing).State == EntityState.Detached) continue; // deleted meanwhile

            var now = _time.GetUtcNow();
            switch (existing.State)
            {
                case OperationClaimState.Completed:
                    return new ClaimResult(ClaimAcquisition.Completed, existing.Reference);
                case OperationClaimState.Unknown:
                case OperationClaimState.InProgress when now - existing.UpdatedAt > StaleAfter:
                    existing.Transition(OperationClaimState.InProgress, now);
                    try
                    {
                        await _db.SaveChangesAsync(cancellationToken);
                        return new ClaimResult(ClaimAcquisition.TakenOver, existing.Reference);
                    }
                    catch (DbUpdateConcurrencyException)
                    {
                        // Somebody else took it over first.
                        await _db.Entry(existing).ReloadAsync(cancellationToken);
                        return new ClaimResult(ClaimAcquisition.Busy, existing.Reference);
                    }
                default:
                    return new ClaimResult(ClaimAcquisition.Busy, existing.Reference);
            }
        }
        return new ClaimResult(ClaimAcquisition.Busy, null);
    }

    public Task CompleteAsync(string key, string? reference, CancellationToken cancellationToken) =>
        TransitionAsync(key, OperationClaimState.Completed, reference, cancellationToken);

    public Task MarkUnknownAsync(string key, CancellationToken cancellationToken) =>
        TransitionAsync(key, OperationClaimState.Unknown, null, cancellationToken);

    public async Task ReleaseAsync(string key, CancellationToken cancellationToken)
    {
        var claim = _db.OperationClaims.Local.FirstOrDefault(c => c.Key == key)
            ?? await _db.OperationClaims.FirstOrDefaultAsync(c => c.Key == key, cancellationToken);
        if (claim is null) return;
        _db.OperationClaims.Remove(claim);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Already gone.
            _db.Entry(claim).State = EntityState.Detached;
        }
    }

    private async Task TransitionAsync(string key, OperationClaimState state, string? reference, CancellationToken cancellationToken)
    {
        var claim = _db.OperationClaims.Local.FirstOrDefault(c => c.Key == key)
            ?? await _db.OperationClaims.FirstOrDefaultAsync(c => c.Key == key, cancellationToken);
        if (claim is null)
        {
            claim = new OperationClaim(key, _time.GetUtcNow());
            _db.OperationClaims.Add(claim);
        }
        claim.Transition(state, _time.GetUtcNow(), reference);
        await _db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Failures an insert of an existing key can surface as: a relational provider's <see cref="DbUpdateException"/>
    /// (unique-key violation), or the EF in-memory provider's <see cref="InvalidOperationException"/> /
    /// <see cref="ArgumentException"/> for the same key. The caller confirms by re-reading the key.
    /// </summary>
    private static bool MayBeDuplicateKey(Exception ex) =>
        ex is (DbUpdateException and not DbUpdateConcurrencyException) or InvalidOperationException or ArgumentException;
}

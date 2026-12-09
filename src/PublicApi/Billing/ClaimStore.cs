using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Claims for billing writes, kept in the app's own store (CatalogContext). The claim is a primary-key
/// insert made BEFORE the Maxio call: the store refuses the second caller.
/// </summary>
public class ClaimStore
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(2);
    private readonly CatalogContext _db;

    public ClaimStore(CatalogContext db) => _db = db;

    /// <summary>
    /// Takes the claim. Returns the claim, or null when another request holds it (caller answers 409).
    /// An InFlight claim left by a crashed request expires after the stale window.
    /// </summary>
    public async Task<MaxioClaim?> TryClaim(string key, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var claim = new MaxioClaim { Key = key, Reference = Guid.NewGuid(), Status = MaxioClaim.InFlight, CreatedAt = DateTimeOffset.UtcNow };
            _db.MaxioClaims.Add(claim);
            try
            {
                await _db.SaveChangesAsync(ct);
                return claim;
            }
            catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
            {
                // The store refused the second claim for this key.
                _db.Entry(claim).State = EntityState.Detached;
                var existing = await _db.MaxioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
                if (existing is null)
                    continue; // released in the meantime: try once more
                if (existing.Status == MaxioClaim.InFlight && DateTimeOffset.UtcNow - existing.CreatedAt > StaleAfter)
                {
                    await Delete(key, existing.Reference, ct);
                    continue;
                }
                return null;
            }
        }
        return null;
    }

    /// <summary>The existing claim for the key, if any (read-only).</summary>
    public Task<MaxioClaim?> Find(string key, CancellationToken ct) =>
        _db.MaxioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);

    /// <summary>Releases the claim once the outcome is settled.</summary>
    public Task Release(MaxioClaim claim, CancellationToken ct) => Delete(claim.Key, claim.Reference, ct);

    /// <summary>Marks the claim unknown: the write may have landed and has not been settled.</summary>
    public async Task MarkUnknown(MaxioClaim claim, CancellationToken ct)
    {
        var row = await _db.MaxioClaims.FirstOrDefaultAsync(c => c.Key == claim.Key && c.Reference == claim.Reference, ct);
        if (row is null) return;
        row.Status = MaxioClaim.Unknown;
        await _db.SaveChangesAsync(ct);
    }

    private async Task Delete(string key, Guid reference, CancellationToken ct)
    {
        var row = await _db.MaxioClaims.FirstOrDefaultAsync(c => c.Key == key && c.Reference == reference, ct);
        if (row is null) return;
        _db.MaxioClaims.Remove(row);
        try { await _db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { /* already gone */ }
    }
}

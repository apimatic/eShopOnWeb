using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Claims taken before a write to Maxio. The primary key on <see cref="MaxioClaim.Key"/> refuses the second caller.
/// </summary>
public class ClaimStore
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(2);
    private readonly CatalogContext _db;

    public ClaimStore(CatalogContext db)
    {
        _db = db;
    }

    /// <summary>Takes the claim; false when another caller holds it.</summary>
    public async Task<bool> TryClaimAsync(string key, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var claim = new MaxioClaim { Key = key };
            _db.MaxioClaims.Add(claim);
            try
            {
                await _db.SaveChangesAsync(ct);
                return true;
            }
            catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
            {
                _db.Entry(claim).State = EntityState.Detached;
            }

            // Refused by the store. A claim never settled (crashed holder) expires.
            var existing = await _db.MaxioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
            if (existing == null)
                continue; // released meanwhile: try again
            if (existing.Result == null && DateTime.UtcNow - existing.CreatedAtUtc > StaleAfter)
            {
                await ReleaseAsync(key, CancellationToken.None);
                continue;
            }
            return false;
        }
        return false;
    }

    public async Task CompleteAsync(string key, string result, CancellationToken ct)
    {
        var claim = await _db.MaxioClaims.FirstOrDefaultAsync(c => c.Key == key, ct);
        if (claim != null)
        {
            claim.Result = result;
            await _db.SaveChangesAsync(ct);
        }
    }

    public async Task ReleaseAsync(string key, CancellationToken ct)
    {
        var claim = await _db.MaxioClaims.FirstOrDefaultAsync(c => c.Key == key, ct);
        if (claim != null)
        {
            _db.MaxioClaims.Remove(claim);
            try { await _db.SaveChangesAsync(ct); }
            catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException) { _db.Entry(claim).State = EntityState.Detached; }
        }
    }
}

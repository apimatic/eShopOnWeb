using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Claims taken in the app's own store before a write goes to Maxio. The claim key is the primary key,
/// so the store refuses a second claim for the same key. A claim is released once the write has settled;
/// a claim older than <see cref="StaleAfter"/> belongs to a crashed caller and is taken over.
/// </summary>
public class MaxioClaims
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(2);
    private readonly CatalogContext _db;

    public MaxioClaims(CatalogContext db)
    {
        _db = db;
    }

    /// <returns>true when the claim was taken, false when another caller holds it.</returns>
    public async Task<bool> TryClaimAsync(string key)
    {
        var stale = await _db.MaxioWriteClaims.Where(c => c.Key == key && c.ClaimedAtUtc < DateTime.UtcNow - StaleAfter).ToListAsync();
        if (stale.Count > 0)
        {
            _db.MaxioWriteClaims.RemoveRange(stale);
            try { await _db.SaveChangesAsync(); }
            catch (DbUpdateException) { _db.ChangeTracker.Clear(); }
        }

        var claim = new MaxioWriteClaim { Key = key, ClaimedAtUtc = DateTime.UtcNow };
        try
        {
            _db.MaxioWriteClaims.Add(claim);
            await _db.SaveChangesAsync();
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            // primary-key violation: somebody else holds the claim
            _db.ChangeTracker.Clear();
            return false;
        }
    }

    public async Task ReleaseAsync(string key)
    {
        var claim = await _db.MaxioWriteClaims.FirstOrDefaultAsync(c => c.Key == key);
        if (claim == null) return;
        _db.MaxioWriteClaims.Remove(claim);
        try { await _db.SaveChangesAsync(); }
        catch (DbUpdateException) { _db.ChangeTracker.Clear(); }
    }
}

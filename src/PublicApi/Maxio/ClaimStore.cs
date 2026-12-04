using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Claim -> SDK call -> release. The claim is a primary-key insert in the catalog database; the store
/// refuses the second claim (DbUpdateException), so a duplicate never reaches Maxio.
/// </summary>
public class ClaimStore
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(2);
    private readonly CatalogContext _db;

    public ClaimStore(CatalogContext db) => _db = db;

    public async Task<bool> TryClaimAsync(string key, CancellationToken ct)
    {
        // A claim left behind by an unknown outcome expires, so one failure is not a permanent refusal.
        var stale = DateTime.UtcNow - StaleAfter;
        var old = await _db.MaxioClaims.Where(c => c.Key == key && c.CreatedUtc < stale).ToListAsync(ct);
        if (old.Count > 0)
        {
            _db.MaxioClaims.RemoveRange(old);
            await _db.SaveChangesAsync(ct);
        }

        _db.MaxioClaims.Add(new MaxioClaim { Key = key, CreatedUtc = DateTime.UtcNow });
        try
        {
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException)
        {
            _db.ChangeTracker.Clear();
            return false;
        }
    }

    public async Task ReleaseAsync(string key)
    {
        _db.ChangeTracker.Clear();
        var rows = await _db.MaxioClaims.Where(c => c.Key == key).ToListAsync();
        if (rows.Count == 0) return;
        _db.MaxioClaims.RemoveRange(rows);
        await _db.SaveChangesAsync();
    }
}

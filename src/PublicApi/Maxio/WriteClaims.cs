using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Claim -> SDK call -> release. The claim is a row whose primary key is the claim key, so the store
/// refuses a second concurrent claim for the same operation before it reaches Maxio.
/// </summary>
public class WriteClaims
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(5);
    private readonly CatalogContext _db;

    public WriteClaims(CatalogContext db)
    {
        _db = db;
    }

    /// <summary>Returns false when somebody else already holds the claim.</summary>
    public async Task<bool> TryClaimAsync(string key, string reference, CancellationToken ct)
    {
        // A claim left behind by a crashed or unknown-outcome request expires.
        var cutoff = DateTimeOffset.UtcNow - StaleAfter;
        var rows = await _db.MaxioWriteClaims.Where(c => c.ClaimKey == key).ToListAsync(ct);
        foreach (var stale in rows.Where(c => c.ClaimedAt < cutoff))
        {
            _db.MaxioWriteClaims.Remove(stale);
            try { await _db.SaveChangesAsync(ct); } catch (DbUpdateException) { _db.ChangeTracker.Clear(); }
        }

        _db.MaxioWriteClaims.Add(new MaxioWriteClaim { ClaimKey = key, Reference = reference, ClaimedAt = DateTimeOffset.UtcNow });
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
        var row = await _db.MaxioWriteClaims.FindAsync(key);
        if (row == null) return;
        _db.MaxioWriteClaims.Remove(row);
        await _db.SaveChangesAsync();
    }
}

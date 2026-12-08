using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Claim-before-call store on the shop's own database. The primary key on the claim key
/// refuses the second caller; the claim is released when the write is settled.
/// </summary>
public class WriteClaims
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(2);
    private readonly CatalogContext _db;

    public WriteClaims(CatalogContext db) => _db = db;

    /// <summary>Returns the claim token (also used as Maxio reference) or null when another caller holds the claim.</summary>
    public async Task<string?> TryClaimAsync(string key, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var claim = new MaxioWriteClaim
            {
                ClaimKey = key,
                Reference = "eshop-" + Guid.NewGuid().ToString("N"),
                CreatedAtUtc = DateTime.UtcNow,
            };
            _db.MaxioWriteClaims.Add(claim);
            try
            {
                await _db.SaveChangesAsync(ct);
                return claim.Reference;
            }
            catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
            {
                // the store refused the duplicate key (InMemory raises InvalidOperationException)
                _db.Entry(claim).State = EntityState.Detached;
            }

            // A claim left behind by a crashed request expires so it cannot block forever.
            var existing = await _db.MaxioWriteClaims.AsNoTracking().FirstOrDefaultAsync(c => c.ClaimKey == key, ct);
            if (existing is null || DateTime.UtcNow - existing.CreatedAtUtc < StaleAfter)
            {
                if (existing is not null) return null;
                continue;
            }
            await ReleaseAsync(key);
        }
        return null;
    }

    public async Task ReleaseAsync(string key)
    {
        var existing = await _db.MaxioWriteClaims.FirstOrDefaultAsync(c => c.ClaimKey == key);
        if (existing is null) return;
        _db.MaxioWriteClaims.Remove(existing);
        await _db.SaveChangesAsync();
    }
}

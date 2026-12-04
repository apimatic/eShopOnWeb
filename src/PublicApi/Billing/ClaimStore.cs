using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Claim -> SDK call -> release. The claim is a write of its own made before the provider call; the
/// primary key on <see cref="MaxioClaim.Key"/> refuses a second concurrent claim.
/// </summary>
public class ClaimStore
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(2);
    private readonly CatalogContext _db;

    public ClaimStore(CatalogContext db)
    {
        _db = db;
    }

    /// <summary>Takes the claim, or returns false when another caller holds it.</summary>
    public async Task<bool> TryClaimAsync(string key, CancellationToken ct)
    {
        var existing = await _db.MaxioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
        if (existing != null && DateTime.UtcNow - existing.CreatedUtc > StaleAfter)
        {
            // a claim whose owner died: expire it so one failure is not a permanent refusal
            await ReleaseAsync(key, ct);
        }

        try
        {
            _db.MaxioClaims.Add(new MaxioClaim { Key = key, CreatedUtc = DateTime.UtcNow });
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException)
        {
            _db.ChangeTracker.Clear();
            return false;
        }
        catch (InvalidOperationException)
        {
            _db.ChangeTracker.Clear();
            return false;
        }
    }

    public async Task ReleaseAsync(string key, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        var rows = await _db.MaxioClaims.Where(c => c.Key == key).ToListAsync(ct);
        if (rows.Count == 0) return;
        _db.MaxioClaims.RemoveRange(rows);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // already released by someone else
            _db.ChangeTracker.Clear();
        }
    }
}

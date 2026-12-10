using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Claims taken before a Maxio write. The store's primary key refuses a second claimant, so the second
/// caller is stopped before it reaches Maxio.
/// </summary>
public class ClaimStore
{
    private readonly CatalogContext _db;

    public ClaimStore(CatalogContext db)
    {
        _db = db;
    }

    /// <summary>Takes the claim; false when somebody else already holds it.</summary>
    public async Task<bool> TryClaimAsync(string key, string owner, string token, CancellationToken ct)
    {
        var claim = new MaxioClaim { Key = key, Owner = owner, AttemptToken = token, CreatedUtc = DateTime.UtcNow };
        try
        {
            _db.MaxioClaims.Add(claim);
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            return false;
        }
    }

    /// <summary>Takes a short lock; a lock older than maxAge (crashed holder) is removed and retaken once.</summary>
    public async Task<bool> TryLockAsync(string key, string owner, TimeSpan maxAge, CancellationToken ct)
    {
        var token = Guid.NewGuid().ToString("N");
        if (await TryClaimAsync(key, owner, token, ct)) return true;

        var existing = await _db.MaxioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
        if (existing == null || DateTime.UtcNow - existing.CreatedUtc <= maxAge) return existing == null && await TryClaimAsync(key, owner, token, ct);

        await ReleaseAsync(key, CancellationToken.None);
        return await TryClaimAsync(key, owner, token, ct);
    }

    public async Task ReleaseAsync(string key, CancellationToken ct)
    {
        try
        {
            var existing = await _db.MaxioClaims.FirstOrDefaultAsync(c => c.Key == key, ct);
            if (existing != null)
            {
                _db.MaxioClaims.Remove(existing);
                await _db.SaveChangesAsync(ct);
            }
        }
        catch (DbUpdateException)
        {
            // already gone
        }
    }
}

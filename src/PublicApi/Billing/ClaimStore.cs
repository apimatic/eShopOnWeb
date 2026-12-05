using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Claims taken before a Maxio write. The claim key is the primary key of the row, so the store
/// refuses a second claim for the same key.
/// </summary>
public class ClaimStore
{
    public static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(120);

    private readonly CatalogContext _db;

    public ClaimStore(CatalogContext db) => _db = db;

    /// <summary>Takes the claim; false when somebody else holds a live one.</summary>
    public async Task<bool> TryClaimAsync(string key, CancellationToken ct)
    {
        if (await InsertAsync(key, ct)) return true;

        // A claim older than the call budget was abandoned (process died, outcome never settled): take it over.
        var existing = await _db.MaxioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
        if (existing is null) return await InsertAsync(key, ct);
        if (DateTime.UtcNow - existing.ClaimedAtUtc <= StaleAfter) return false;

        await ReleaseAsync(key, ct);
        return await InsertAsync(key, ct);
    }

    private async Task<bool> InsertAsync(string key, CancellationToken ct)
    {
        var claim = new MaxioClaim { Key = key, ClaimedAtUtc = DateTime.UtcNow };
        try
        {
            _db.MaxioClaims.Add(claim);
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            // The store refused the second claim for this primary key.
            _db.Entry(claim).State = EntityState.Detached;
            return false;
        }
    }

    public async Task ReleaseAsync(string key, CancellationToken ct)
    {
        try
        {
            var row = await _db.MaxioClaims.FirstOrDefaultAsync(c => c.Key == key, ct);
            if (row is null) return;
            _db.MaxioClaims.Remove(row);
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // already released by someone else
        }
    }
}

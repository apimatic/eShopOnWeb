using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Claims a Maxio write in the catalog store before the SDK is called.</summary>
public class MaxioClaimStore
{
    private readonly CatalogContext _db;

    public MaxioClaimStore(CatalogContext db) => _db = db;

    /// <summary>Inserts the claim row; false when another caller already holds it (primary-key refusal).</summary>
    public async Task<bool> TryClaimAsync(string key)
    {
        var claim = new MaxioWriteClaim { Key = key, ClaimedAt = DateTimeOffset.UtcNow };
        try
        {
            _db.MaxioWriteClaims.Add(claim);
            await _db.SaveChangesAsync();
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException || ex is InvalidOperationException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            return false;
        }
    }

    public async Task ReleaseAsync(string key)
    {
        var rows = await _db.MaxioWriteClaims.Where(c => c.Key == key).ToListAsync();
        _db.MaxioWriteClaims.RemoveRange(rows);
        await _db.SaveChangesAsync();
    }
}

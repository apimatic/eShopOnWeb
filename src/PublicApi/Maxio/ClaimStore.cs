using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Durable claims in the catalog database. The claim is a write of its own made before the Maxio call; the primary
/// key makes the store refuse a second claim for the same key, so a duplicate request never reaches Maxio.
/// </summary>
public class ClaimStore
{
    private readonly CatalogContext _db;

    public ClaimStore(CatalogContext db) => _db = db;

    /// <summary>Takes the claim. False when the key is already claimed (the store refused the second one).</summary>
    public async Task<bool> TryClaimAsync(string key, string token, CancellationToken ct)
    {
        var claim = new MaxioClaim { ClaimKey = key, Token = token };
        _db.MaxioClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            return false;
        }
    }

    public async Task<MaxioClaim?> GetAsync(string key, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        return await _db.MaxioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.ClaimKey == key, ct);
    }

    public async Task CompleteAsync(string key, string resultId)
    {
        _db.ChangeTracker.Clear();
        var claim = await _db.MaxioClaims.FirstOrDefaultAsync(c => c.ClaimKey == key);
        if (claim is null) return;
        claim.ResultId = resultId;
        await _db.SaveChangesAsync();
    }

    /// <summary>Releases a claim, e.g. because Maxio refused the call. Takes no token: it must run even when the request was aborted.</summary>
    public async Task ReleaseAsync(string key)
    {
        _db.ChangeTracker.Clear();
        var claim = await _db.MaxioClaims.FirstOrDefaultAsync(c => c.ClaimKey == key);
        if (claim is null) return;
        _db.MaxioClaims.Remove(claim);
        await _db.SaveChangesAsync();
    }
}

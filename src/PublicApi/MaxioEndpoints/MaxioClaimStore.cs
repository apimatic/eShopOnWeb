using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.MaxioEndpoints;

/// <summary>
/// Claims taken in the catalog database before a non-repeatable Maxio write. The claim key is the table's
/// primary key, so the store itself refuses the second claim.
/// </summary>
public class MaxioClaimStore
{
    private readonly CatalogContext _db;

    public MaxioClaimStore(CatalogContext db)
    {
        _db = db;
    }

    /// <summary>Claim insert. Returns the new claim, or null when someone else already holds the key.</summary>
    public async Task<MaxioClaim?> TryClaimAsync(string key, string result, CancellationToken ct)
    {
        var claim = new MaxioClaim { Key = key, Token = Guid.NewGuid().ToString("N"), Result = result, CreatedUtc = DateTime.UtcNow };
        _db.MaxioClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
            return claim;
        }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException or InvalidOperationException)
        {
            // The key is the primary key: the store refused the second claim (the in-memory provider reports
            // it as an ArgumentException, SQL Server as a DbUpdateException).
            _db.Entry(claim).State = EntityState.Detached;
            return null;
        }
    }

    public async Task<MaxioClaim?> GetAsync(string key, CancellationToken ct)
    {
        return await _db.MaxioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
    }

    /// <summary>Takes over a stale claim. Only one caller wins: the token is a concurrency token.</summary>
    public async Task<MaxioClaim?> TryTakeOverAsync(MaxioClaim seen, string result, CancellationToken ct)
    {
        var row = await _db.MaxioClaims.FirstOrDefaultAsync(c => c.Key == seen.Key && c.Token == seen.Token, ct);
        if (row == null)
        {
            return null;
        }

        row.Token = Guid.NewGuid().ToString("N");
        row.Result = result;
        row.CreatedUtc = DateTime.UtcNow;
        try
        {
            await _db.SaveChangesAsync(ct);
            return row;
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.Entry(row).State = EntityState.Detached;
            return null;
        }
    }

    public async Task CompleteAsync(MaxioClaim claim, string result, CancellationToken ct)
    {
        var row = await _db.MaxioClaims.FirstOrDefaultAsync(c => c.Key == claim.Key && c.Token == claim.Token, ct);
        if (row == null)
        {
            return;
        }

        row.Result = result;
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>Releases the claim (the provider refused the call, or the claim was only a lock).</summary>
    public async Task ReleaseAsync(MaxioClaim claim, CancellationToken ct)
    {
        var row = await _db.MaxioClaims.FirstOrDefaultAsync(c => c.Key == claim.Key && c.Token == claim.Token, ct);
        if (row == null)
        {
            return;
        }

        _db.MaxioClaims.Remove(row);
        await _db.SaveChangesAsync(ct);
    }
}

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// Claims kept in the application database. The primary key refuses a second claim for the same key,
/// so a second caller is stopped before it reaches Maxio.
/// </summary>
public class BillingClaimStore
{
    public const string PENDING = "pending";
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(2);
    private readonly CatalogContext _db;

    public BillingClaimStore(CatalogContext db)
    {
        _db = db;
    }

    /// <summary>Takes the claim. Returns false when another caller already holds it.</summary>
    public async Task<bool> TryClaimAsync(string key, string value, CancellationToken ct)
    {
        // An unsettled claim that was never completed (crashed caller) expires.
        var cutoff = DateTimeOffset.UtcNow - StaleAfter;
        var existing = await _db.BillingClaims.FirstOrDefaultAsync(c => c.Key == key, ct);
        if (existing != null && existing.Value.StartsWith(PENDING, StringComparison.Ordinal) && existing.CreatedAt < cutoff)
        {
            _db.BillingClaims.Remove(existing);
            await _db.SaveChangesAsync(ct);
            existing = null;
        }
        if (existing != null) return false; // held by someone else

        var claim = new BillingClaim { Key = key, Value = value, CreatedAt = DateTimeOffset.UtcNow };
        _db.BillingClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct); // the primary key refuses the second claim
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            return false;
        }
    }

    public async Task<string?> GetAsync(string key, CancellationToken ct)
    {
        var c = await _db.BillingClaims.AsNoTracking().FirstOrDefaultAsync(x => x.Key == key, ct);
        return c?.Value;
    }

    public async Task CompleteAsync(string key, string value, CancellationToken ct)
    {
        var c = await _db.BillingClaims.FirstOrDefaultAsync(x => x.Key == key, ct);
        if (c == null) return;
        c.Value = value;
        await _db.SaveChangesAsync(ct);
    }

    public async Task ReleaseAsync(string key, CancellationToken ct)
    {
        var c = await _db.BillingClaims.FirstOrDefaultAsync(x => x.Key == key, ct);
        if (c == null) return;
        _db.BillingClaims.Remove(c);
        await _db.SaveChangesAsync(ct);
    }
}

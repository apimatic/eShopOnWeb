using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Claims on billing writes, kept in the shop's own store. The claim is a write made before the Maxio call;
/// the primary key refuses the second claimant, so a duplicate never reaches Maxio.
/// </summary>
public class BillingClaims
{
    private readonly CatalogContext _db;

    public BillingClaims(CatalogContext db)
    {
        _db = db;
    }

    /// <summary>Claims <paramref name="key"/>; throws <see cref="DuplicateException"/> (409) when it is taken.</summary>
    public async Task ClaimAsync(string key, string takenMessage, CancellationToken ct)
    {
        var claim = new BillingClaim { Key = key, CreatedAt = DateTimeOffset.UtcNow };
        _db.BillingClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            throw new DuplicateException(takenMessage);
        }
    }

    /// <summary>Records the result against a held claim.</summary>
    public async Task SetResultAsync(string key, string result, CancellationToken ct)
    {
        var claim = await _db.BillingClaims.FindAsync(new object[] { key }, ct);
        if (claim is null) return;
        claim.Result = result;
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>Releases a claim (idempotent).</summary>
    public async Task ReleaseAsync(string key)
    {
        var claim = await _db.BillingClaims.FindAsync(key);
        if (claim is null) return;
        _db.BillingClaims.Remove(claim);
        await _db.SaveChangesAsync();
    }
}

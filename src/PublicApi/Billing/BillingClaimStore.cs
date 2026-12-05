using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Claim -> SDK call -> release. The claim is its own write, made before the call to Maxio;
/// the primary key on the claim row refuses a second concurrent claim.
/// </summary>
public class BillingClaimStore
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(2);
    private readonly CatalogContext _db;

    public BillingClaimStore(CatalogContext db)
    {
        _db = db;
    }

    public async Task ClaimAsync(string key, CancellationToken ct)
    {
        var cutoff = DateTimeOffset.UtcNow - StaleAfter;
        var existing = await _db.BillingClaims.Where(c => c.Key == key).ToListAsync(ct);
        var stale = existing.Where(s => s.ClaimedAt < cutoff).ToList();
        if (stale.Count > 0)
        {
            _db.BillingClaims.RemoveRange(stale);
            try { await _db.SaveChangesAsync(ct); }
            catch (DbUpdateException) { /* another sweeper removed it first */ }
        }

        var claim = new BillingClaim { Key = key, ClaimedAt = DateTimeOffset.UtcNow };
        _db.BillingClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            throw new DuplicateException("The same billing request is already being processed; retry shortly.");
        }
    }

    public async Task ReleaseAsync(string key, CancellationToken ct)
    {
        try
        {
            var row = await _db.BillingClaims.FindAsync(new object[] { key }, ct);
            if (row != null)
            {
                _db.BillingClaims.Remove(row);
                await _db.SaveChangesAsync(ct);
            }
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // the claim expires on its own (StaleAfter)
        }
    }
}

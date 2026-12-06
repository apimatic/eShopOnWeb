using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Claim -> SDK call -> release. The claim is an insert of a row whose string primary key refuses a second claimant,
/// so a second caller is stopped before it reaches Maxio. Stored in CatalogContext (the store the app keeps its records in).
/// </summary>
public class BillingClaims
{
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);
    private readonly CatalogContext _db;

    public BillingClaims(CatalogContext db) => _db = db;

    /// <summary>Takes the claim or throws 409. Returns the claim id (usable as a Maxio reference).</summary>
    public async Task<Guid> ClaimAsync(string key, string operation, CancellationToken ct)
    {
        await DeleteExpiredAsync(key, ct);
        var claim = new BillingClaim
        {
            Key = key,
            ClaimId = Guid.NewGuid(),
            Operation = operation,
            State = BillingClaim.InFlight,
            CreatedAtUtc = DateTime.UtcNow,
            LeaseExpiresAtUtc = DateTime.UtcNow.Add(Lease),
        };
        _db.BillingClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)   // the in-memory store raises ArgumentException for a duplicate key
        {
            _db.Entry(claim).State = EntityState.Detached;
            throw new BillingException(409, "Another request for the same billing change is already in progress; try again shortly.", ex);
        }
        return claim.ClaimId;
    }

    /// <summary>Releases the claim once the outcome is settled (applied, or refused by the provider).</summary>
    public async Task ReleaseAsync(string key)
    {
        var row = await _db.BillingClaims.FirstOrDefaultAsync(c => c.Key == key);
        if (row == null) return;
        _db.BillingClaims.Remove(row);
        try { await _db.SaveChangesAsync(); }
        catch (DbUpdateException) { _db.ChangeTracker.Clear(); }
    }

    /// <summary>Marks the claim Unknown: the write may have landed and could not be settled; keeps duplicates out until the lease ends.</summary>
    public async Task MarkUnknownAsync(string key)
    {
        var row = await _db.BillingClaims.FirstOrDefaultAsync(c => c.Key == key);
        if (row == null) return;
        row.State = BillingClaim.Unknown;
        row.LeaseExpiresAtUtc = DateTime.UtcNow.Add(Lease);
        try { await _db.SaveChangesAsync(); }
        catch (DbUpdateException) { _db.ChangeTracker.Clear(); }
    }

    private async Task DeleteExpiredAsync(string key, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var expired = await _db.BillingClaims.Where(c => c.Key == key && c.LeaseExpiresAtUtc < now).ToListAsync(ct);
        if (expired.Count == 0) return;
        _db.BillingClaims.RemoveRange(expired);
        try { await _db.SaveChangesAsync(ct); }
        catch (DbUpdateException) { _db.ChangeTracker.Clear(); }
    }
}

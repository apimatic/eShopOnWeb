using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Claims on billing writes, kept in the app's own store. The claim key is the primary key,
/// so the store itself refuses a second claim for the same operation.
/// </summary>
public class BillingClaimStore
{
    private readonly CatalogContext _db;

    public BillingClaimStore(CatalogContext db) => _db = db;

    /// <summary>Takes the claim; returns false when somebody else already holds it.</summary>
    public async Task<bool> TryClaimAsync(string key, CancellationToken ct)
    {
        var claim = new BillingClaim { Key = key, Status = "pending", CreatedUtc = DateTime.UtcNow };
        try
        {
            _db.BillingClaims.Add(claim);
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException || ex is InvalidOperationException || ex is ArgumentException)
        {
            // second claim refused by the primary key
            _db.Entry(claim).State = EntityState.Detached;
            return false;
        }
    }

    public async Task<BillingClaim?> GetAsync(string key, CancellationToken ct)
        => await _db.BillingClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);

    public async Task CompleteAsync(string key, string? externalId, CancellationToken ct)
    {
        var claim = await _db.BillingClaims.FirstOrDefaultAsync(c => c.Key == key, ct);
        if (claim == null) return;
        claim.Status = "done";
        claim.ExternalId = externalId;
        await _db.SaveChangesAsync(ct);
    }

    public async Task ReleaseAsync(string key)
    {
        // Release must happen even when the request was cancelled.
        var claim = await _db.BillingClaims.FirstOrDefaultAsync(c => c.Key == key);
        if (claim == null) return;
        _db.BillingClaims.Remove(claim);
        await _db.SaveChangesAsync();
    }
}

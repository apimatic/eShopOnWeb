using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

internal sealed class BillingClaimStore(DbContextOptions<CatalogContext> options)
{
    // No HTTP calls inside a transaction. The primary key, not the preliminary
    // read or a process-local lock, arbitrates simultaneous first requests.
    public async Task<(BillingClaim Claim, bool Acquired)> TryClaimAsync(BillingClaim intent, CancellationToken ct)
    {
        await using var db = new CatalogContext(options);
        var existing = await db.BillingClaims.FindAsync([intent.Site, intent.Reference], ct);
        if (existing != null) return (existing, false);

        db.Add(intent);
        try
        {
            await db.SaveChangesAsync(ct);
            return (intent, true);
        }
        catch (Exception e) when ((db.Database.IsInMemory() && e is ArgumentException) ||
            (db.Database.IsSqlServer() && e is DbUpdateException))
        {
            await using var fresh = new CatalogContext(options);
            var winner = await fresh.BillingClaims.FindAsync([intent.Site, intent.Reference], ct);
            if (winner == null) throw;
            return (winner, false);
        }
    }

    public async Task CompleteAsync(BillingClaim claim, int? id, CancellationToken ct)
    {
        await using var db = new CatalogContext(options);
        db.Attach(claim);
        claim.ProviderId = id;
        claim.CheckedAt = DateTimeOffset.UtcNow;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // A concurrent reconciliation can only replace a pending result.
            var saved = await db.BillingClaims.AsNoTracking().SingleOrDefaultAsync(
                c => c.Site == claim.Site && c.Reference == claim.Reference, ct);
            if (saved?.ProviderId == null || (id != null && saved.ProviderId != id)) throw;
        }
    }

    public async Task ReleaseAsync(BillingClaim claim)
    {
        // The original request may have been cancelled during preflight.
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await using var db = new CatalogContext(options);
        db.Remove(claim);
        await db.SaveChangesAsync(cleanup.Token);
    }
}

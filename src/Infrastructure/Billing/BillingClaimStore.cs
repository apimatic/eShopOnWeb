using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

// Short, independent units of work: no transaction or tracked request state spans an HTTP call.
internal sealed class BillingClaimStore(DbContextOptions<CatalogContext> options, BillingSite site, TimeProvider clock)
{
    public async Task<BillingClaim?> ReadAsync(string reference, CancellationToken ct)
    {
        await using var db = new CatalogContext(options);
        return await db.Set<BillingClaim>().FindAsync([site.Key, reference], ct);
    }

    public async Task<BillingClaim> AcquireAsync(BillingClaim candidate, CancellationToken ct)
    {
        var existing = await ReadAsync(candidate.Reference, ct);
        if (existing != null) return existing;

        await using var db = new CatalogContext(options);
        candidate.CreatedUtc = clock.GetUtcNow().UtcDateTime;
        candidate.CheckAfterUtc = candidate.CreatedUtc.AddMinutes(1);
        db.Add(candidate);
        try
        {
            await db.SaveChangesAsync(ct);
            return candidate;
        }
        catch (Exception e) when (db.Database.IsInMemory() ? e is ArgumentException : IsSqlDuplicate(e))
        {
            // Check the exact key in a fresh context, not the losing change tracker.
            var winner = await ReadAsync(candidate.Reference, ct);
            if (winner == null) throw;
            return winner;
        }
    }

    private static bool IsSqlDuplicate(Exception error) =>
        error is DbUpdateException { InnerException: SqlException { Number: 2627 or 2601 } };

    public async Task<bool> HasPendingAsync(string customerReference, CancellationToken ct)
    {
        await using var db = new CatalogContext(options);
        return await db.Set<BillingClaim>().AnyAsync(c => c.Site == site.Key && c.CustomerReference == customerReference &&
            c.ProviderId == null, ct);
    }

    public async Task<List<BillingClaim>> DueAsync(CancellationToken ct)
    {
        await using var db = new CatalogContext(options);
        return await db.Set<BillingClaim>().Where(c => c.Site == site.Key && c.ProviderId == null && c.CheckAfterUtc <= clock.GetUtcNow().UtcDateTime)
            .OrderBy(c => c.CheckAfterUtc).Take(20).ToListAsync(ct);
    }

    public async Task CompleteAsync(BillingClaim claim, int id, CancellationToken ct)
    {
        await using var db = new CatalogContext(options);
        db.Attach(claim);
        claim.ProviderId = id;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            if ((await ReadAsync(claim.Reference, ct))?.ProviderId != id) throw;
        }
    }

    public async Task ReleaseAsync(BillingClaim claim, CancellationToken ct)
    {
        await using var db = new CatalogContext(options);
        db.Remove(claim);
        await db.SaveChangesAsync(ct);
    }

    public async Task DeferAsync(BillingClaim claim, CancellationToken ct)
    {
        await using var db = new CatalogContext(options);
        db.Attach(claim);
        var now = clock.GetUtcNow().UtcDateTime;
        claim.CheckAfterUtc = now.AddMinutes(Math.Clamp((now - claim.CreatedUtc).TotalMinutes, 1, 60));
        await db.SaveChangesAsync(ct);
    }
}

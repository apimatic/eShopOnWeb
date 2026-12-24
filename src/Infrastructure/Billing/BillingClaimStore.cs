using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

internal sealed class BillingClaimStore(DbContextOptions<CatalogContext> options, TimeProvider clock)
{
    public async Task<bool> TryClaimAsync(BillingClaim claim, CancellationToken ct)
    {
        await using var db = new CatalogContext(options);
        claim.CheckAfterUtc = clock.GetUtcNow().UtcDateTime.AddMinutes(1);
        db.BillingClaims.Add(claim);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when ((db.Database.IsInMemory() && ex is ArgumentException)
            || (db.Database.IsSqlServer() && IsDuplicateKey(ex)))
        {
            await using var check = new CatalogContext(options);
            if (await check.BillingClaims.AnyAsync(c => c.Key == claim.Key && c.Owner != claim.Owner, ct))
                return false;
            throw;
        }
    }

    private static bool IsDuplicateKey(Exception ex) =>
        ex is DbUpdateException { InnerException: SqlException { Number: 2627 or 2601 } };

    public async Task ReleaseAsync(BillingClaim claim, CancellationToken ct)
    {
        await using var db = new CatalogContext(options);
        db.Remove(claim);
        await db.SaveChangesAsync(ct);
    }

    public async Task CompleteAsync(BillingClaim claim, int id, CancellationToken ct)
    {
        await using var db = new CatalogContext(options);
        db.Attach(claim);
        claim.ProviderId = id;
        await db.SaveChangesAsync(ct);
    }

    public async Task<List<BillingClaim>> DueAsync(string scope, CancellationToken ct)
    {
        await using var db = new CatalogContext(options);
        var now = clock.GetUtcNow().UtcDateTime;
        return await db.BillingClaims.AsNoTracking()
            .Where(c => c.ProviderId == null && c.CheckAfterUtc <= now && c.Key.StartsWith(scope))
            .OrderBy(c => c.CheckAfterUtc).Take(20).ToListAsync(ct);
    }

    public async Task DeferAsync(BillingClaim claim, CancellationToken ct)
    {
        await using var db = new CatalogContext(options);
        db.Attach(claim);
        claim.CheckAfterUtc = clock.GetUtcNow().UtcDateTime.AddMinutes(1 << Math.Min(++claim.Checks, 6));
        await db.SaveChangesAsync(ct);
    }
}

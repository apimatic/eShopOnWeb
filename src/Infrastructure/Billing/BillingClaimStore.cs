using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

internal sealed class BillingClaimStore(DbContextOptions<CatalogContext> options, MaxioSettings settings, TimeProvider clock)
{
    public async Task<bool> TryClaimAsync(BillingClaim claim, CancellationToken ct)
    {
        await using var db = new CatalogContext(options);
        claim.CreatedAt = clock.GetUtcNow();
        claim.CheckAfter = claim.CreatedAt.AddSeconds(30);
        db.Add(claim);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException { InnerException: SqlException { Number: 2601 or 2627 } }
            || db.Database.IsInMemory() && ex is ArgumentException)
        {
            await using var check = new CatalogContext(options);
            if (!await check.Set<BillingClaim>().AnyAsync(c => c.Reference == claim.Reference, ct)) throw;
            return false;
        }
    }

    public async Task<bool> HasPendingAsync(string customerReference, CancellationToken ct)
    {
        await using var db = new CatalogContext(options);
        return await db.Set<BillingClaim>().AnyAsync(c => c.CustomerReference == customerReference &&
            c.ProviderId == null && (c.Family == null || c.Family == settings.ProductFamilyHandle), ct);
    }

    public async Task<List<BillingClaim>> DueAsync(CancellationToken ct)
    {
        await using var db = new CatalogContext(options);
        var now = clock.GetUtcNow();
        return await db.Set<BillingClaim>().AsNoTracking()
            .Where(c => c.Site == settings.Site && c.ProviderId == null && c.CheckAfter <= now)
            .OrderBy(c => c.CheckAfter).Take(20).ToListAsync(ct);
    }

    public async Task RecordAsync(BillingClaim claim, int? providerId, CancellationToken ct)
    {
        await using var db = new CatalogContext(options);
        db.Attach(claim);
        claim.Version = Guid.NewGuid();
        claim.ProviderId = providerId;
        if (providerId == null)
        {
            claim.Checks++;
            claim.CheckAfter = clock.GetUtcNow().AddMinutes(Math.Min(60, Math.Pow(2, claim.Checks)));
        }
        await db.SaveChangesAsync(ct);
    }

    public async Task ReleaseAsync(BillingClaim claim, CancellationToken ct)
    {
        await using var db = new CatalogContext(options);
        db.Remove(claim);
        await db.SaveChangesAsync(ct);
    }
}

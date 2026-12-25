using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

// Short, isolated units of work. Never hold a transaction over a provider call.
internal sealed class BillingClaimStore(DbContextOptions<CatalogContext> options)
{
    public async Task<bool> TryClaimAsync(BillingClaim claim, CancellationToken ct)
    {
        await using var db = new CatalogContext(options);
        db.BillingClaims.Add(claim);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException)
        {
            // Treat the insert as contested only if this exact PK was committed.
            if (await GetAsync(claim, ct) == null) throw;
            return false;
        }
        catch (ArgumentException) when (db.Database.IsInMemory())
        {
            if (await GetAsync(claim, ct) == null) throw;
            return false;
        }
    }

    public async Task<BillingClaim?> GetAsync(BillingClaim claim, CancellationToken ct)
    {
        await using var db = new CatalogContext(options);
        return await db.BillingClaims.FindAsync([claim.SiteId, claim.Reference], ct);
    }

    public async Task<bool> PendingAsync(int site, string customer, CancellationToken ct)
    {
        await using var db = new CatalogContext(options);
        return await db.BillingClaims.AnyAsync(c => c.SiteId == site && c.CustomerReference == customer && c.ProviderId == null, ct);
    }

    public async Task<List<BillingClaim>> DueAsync(CancellationToken ct)
    {
        await using var db = new CatalogContext(options);
        return await db.BillingClaims.Where(c => c.ProviderId == null && c.CheckAfter <= DateTimeOffset.UtcNow)
            .OrderBy(c => c.CheckAfter).Take(20).ToListAsync(ct);
    }

    public async Task ReleaseAsync(BillingClaim claim, CancellationToken ct)
    {
        await using var db = new CatalogContext(options);
        db.BillingClaims.Remove(claim);
        await db.SaveChangesAsync(ct);
    }

    public async Task RecordAsync(BillingClaim claim, int? providerId, CancellationToken ct)
    {
        await using var db = new CatalogContext(options);
        db.Attach(claim);
        claim.ProviderId = providerId;
        claim.Version = Guid.NewGuid();
        if (providerId == null)
        {
            claim.Checks++;
            claim.CheckAfter = DateTimeOffset.UtcNow.AddMinutes(Math.Min(60, 1 << Math.Min(claim.Checks, 6)));
        }
        await db.SaveChangesAsync(ct);
    }
}

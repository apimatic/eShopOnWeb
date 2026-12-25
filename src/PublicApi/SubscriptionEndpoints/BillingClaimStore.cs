using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class BillingClaimStore(IServiceScopeFactory scopes)
{
    public async Task<bool> TryInsertAsync(BillingWriteClaim claim, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        try
        {
            db.BillingWriteClaims.Add(claim);
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
        {
            return false;
        }
        catch (Exception ex) when (db.Database.IsInMemory() &&
            (ex is ArgumentException || ex is DbUpdateException { InnerException: ArgumentException }))
        {
            // EF's in-memory provider signals a primary-key collision at dictionary insert.
            if (await db.BillingWriteClaims.AsNoTracking().AnyAsync(c => c.SiteId == claim.SiteId &&
                c.Reference == claim.Reference, ct)) return false;
            throw;
        }
    }

    public async Task UpdateAsync(BillingWriteClaim claim, int? providerId, bool release, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var current = await db.BillingWriteClaims.FindAsync([claim.SiteId, claim.Reference], ct);
        if (current?.AttemptId != claim.AttemptId || current.ProviderId.HasValue) return;
        if (release) db.BillingWriteClaims.Remove(current);
        else
        {
            current.ProviderId = providerId;
            current.CheckAfter = DateTimeOffset.UtcNow.AddMinutes(2);
        }
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { } // The attempt was superseded before this result was recorded.
    }

    public async Task<List<BillingWriteClaim>> GetDueAsync(int siteId, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var now = DateTimeOffset.UtcNow;
        return await db.BillingWriteClaims.AsNoTracking().Where(c => c.SiteId == siteId && c.ProviderId == null && c.CheckAfter <= now)
            .OrderBy(c => c.CheckAfter).Take(10).ToListAsync(ct);
    }
}

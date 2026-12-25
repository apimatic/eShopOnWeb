using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class BillingClaimStore(CatalogContext db)
{
    internal Task<BillingClaim?> ReadAsync(string reference, CancellationToken ct) =>
        db.BillingClaims.AsNoTracking().SingleOrDefaultAsync(x => x.Reference == reference, ct);

    internal Task<bool> HasDueAsync(CancellationToken ct) => db.BillingClaims.AnyAsync(x =>
        x.PlanHandle != null && x.ProviderId == null && x.CheckAfter <= DateTimeOffset.UtcNow, ct);

    internal Task<BillingClaim[]> DueAsync(string site, CancellationToken ct) =>
        db.BillingClaims.AsNoTracking().Where(x => x.Site == site && x.PlanHandle != null &&
            x.ProviderId == null && x.CheckAfter <= DateTimeOffset.UtcNow)
            .OrderBy(x => x.CheckAfter).ThenBy(x => x.Reference).Take(10).ToArrayAsync(ct);

    internal async Task<bool> TryClaimAsync(BillingClaim claim, CancellationToken ct)
    {
        db.BillingClaims.Add(claim);
        try { await db.SaveChangesAsync(ct); return true; }
        catch (Exception ex) when (ex is DbUpdateException { InnerException: SqlException { Number: 2601 or 2627 } } ||
            db.Database.IsInMemory() && ex is ArgumentException)
        {
            db.Entry(claim).State = EntityState.Detached;
            if (await ReadAsync(claim.Reference, ct) is not null) return false;
            throw;
        }
        finally { db.Entry(claim).State = EntityState.Detached; }
    }

    internal Task<bool> TryDispatchAsync(BillingClaim claim, CancellationToken ct) =>
        UpdateAsync(claim, entry => entry.Property(x => x.Dispatched).CurrentValue = true, ct);

    internal Task<bool> CompleteAsync(BillingClaim claim, int providerId, CancellationToken ct) =>
        UpdateAsync(claim, entry => entry.Property(x => x.ProviderId).CurrentValue = providerId, ct);

    internal Task<bool> DeferAsync(BillingClaim claim, CancellationToken ct) =>
        UpdateAsync(claim, entry => entry.Property(x => x.CheckAfter).CurrentValue = DateTimeOffset.UtcNow.AddMinutes(1), ct);

    internal Task<bool> ReleaseAsync(BillingClaim claim, CancellationToken ct) =>
        UpdateAsync(claim, entry => entry.State = EntityState.Deleted, ct);

    private async Task<bool> UpdateAsync(BillingClaim claim, Action<Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry<BillingClaim>> update,
        CancellationToken ct)
    {
        var entry = db.Attach(claim);
        try
        {
            update(entry);
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateConcurrencyException) { return false; }
        finally { entry.State = EntityState.Detached; }
    }
}

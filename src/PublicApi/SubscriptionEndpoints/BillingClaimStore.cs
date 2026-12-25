using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class BillingClaimStore(CatalogContext db, MaxioSettings settings)
{
    public async Task<bool> TryInsertAsync(BillingClaim claim, CancellationToken ct)
    {
        db.BillingClaims.Add(claim);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException ex) when (!db.Database.IsInMemory() && IsDuplicateSqlKey(ex))
        {
            db.Entry(claim).State = EntityState.Detached;
            return false;
        }
        catch (ArgumentException) when (db.Database.IsInMemory())
        {
            db.Entry(claim).State = EntityState.Detached;
            if (await db.BillingClaims.AsNoTracking().AnyAsync(c => c.Reference == claim.Reference, ct)) return false;
            throw;
        }
    }

    // Keep the SQL provider dependency out of the in-memory execution path.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IsDuplicateSqlKey(DbUpdateException ex) => ex.InnerException is SqlException { Number: 2601 or 2627 };

    public Task ConfirmAsync(BillingClaim claim, int id, CancellationToken ct)
    {
        claim.ProviderId = id;
        return db.SaveChangesAsync(ct);
    }

    public Task ReleaseAsync(BillingClaim claim, CancellationToken ct)
    {
        db.BillingClaims.Remove(claim);
        return db.SaveChangesAsync(ct);
    }

    public Task<BillingClaim?> OldestPendingAsync(DateTimeOffset cutoff, CancellationToken ct) => db.BillingClaims
        .Where(c => c.Site == settings.SiteKey && c.ProviderId == null && c.LastCheckedAt < cutoff)
        .OrderBy(c => c.LastCheckedAt).FirstOrDefaultAsync(ct);

    public Task RecordCheckAsync(BillingClaim claim, CancellationToken ct)
    {
        claim.LastCheckedAt = DateTimeOffset.UtcNow;
        return db.SaveChangesAsync(ct);
    }
}

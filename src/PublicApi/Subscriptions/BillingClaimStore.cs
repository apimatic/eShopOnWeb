using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class BillingClaimStore(CatalogContext db)
{
    public async Task<BillingClaim?> TryAcquireAsync(string key, CancellationToken ct)
    {
        var claim = new BillingClaim { Key = key };
        db.BillingClaims.Add(claim);
        try
        {
            await db.SaveChangesAsync(ct);
            return claim;
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
        {
            db.Entry(claim).State = EntityState.Detached;
            return null;
        }
        catch (ArgumentException) when (db.Database.IsInMemory())
        {
            db.Entry(claim).State = EntityState.Detached;
            if (!await db.BillingClaims.AsNoTracking().AnyAsync(row => row.Key == key, ct)) throw;
            return null;
        }
    }

    public async Task CompleteAsync(BillingClaim claim, int providerId, CancellationToken ct)
    {
        claim.ProviderId = providerId;
        await db.SaveChangesAsync(ct);
    }

    public async Task RecordIfReservedAsync(string key, int providerId, CancellationToken ct)
    {
        var claim = await db.BillingClaims.FindAsync([key], ct);
        if (claim?.ProviderId is { } recorded && recorded != providerId) throw BillingException.InvalidResponse();
        if (claim != null && claim.ProviderId == null) await CompleteAsync(claim, providerId, ct);
    }

    // Only the owner of a newly inserted claim may release it, after an explicit refusal.
    public async Task ReleaseAsync(BillingClaim claim, CancellationToken ct)
    {
        db.BillingClaims.Remove(claim);
        await db.SaveChangesAsync(ct);
    }
}

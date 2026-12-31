using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class BillingWriteClaims(CatalogContext db)
{
    public async Task<BillingWriteClaim?> TryAcquireAsync(string id, CancellationToken cancellationToken)
    {
        var claim = new BillingWriteClaim { Id = id };
        db.BillingWriteClaims.Add(claim);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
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
            if (await db.BillingWriteClaims.AnyAsync(entry => entry.Id == id, cancellationToken))
            {
                return null;
            }

            throw;
        }
    }

    public async Task CompleteAsync(string id, int providerId, CancellationToken cancellationToken)
    {
        var claim = await db.BillingWriteClaims.FindAsync(new object[] { id }, cancellationToken);
        if (claim is not null && claim.ProviderId != providerId)
        {
            claim.ProviderId = providerId;
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    public async Task ReleaseAsync(BillingWriteClaim claim, CancellationToken cancellationToken)
    {
        db.BillingWriteClaims.Remove(claim);
        await db.SaveChangesAsync(cancellationToken);
    }
}

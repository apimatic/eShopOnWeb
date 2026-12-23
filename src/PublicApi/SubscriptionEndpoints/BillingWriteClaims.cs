using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class BillingWriteClaims(AppIdentityDbContext db)
{
    public async Task<BillingWriteClaim?> TryAddAsync(string key, CancellationToken cancellationToken)
    {
        var claim = new BillingWriteClaim { Id = key, CreatedAt = DateTimeOffset.UtcNow };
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
            if (await db.BillingWriteClaims.AnyAsync(row => row.Id == key, cancellationToken))
            {
                return null;
            }

            throw;
        }
    }

    public async Task RecordExistingAsync(string key, int providerId, CancellationToken cancellationToken)
    {
        var claim = await db.BillingWriteClaims.FindAsync(new object[] { key }, cancellationToken);
        if (claim is { ProviderId: null })
        {
            await CompleteAsync(claim, providerId, cancellationToken);
        }
    }

    public async Task CompleteAsync(BillingWriteClaim claim, int providerId, CancellationToken cancellationToken)
    {
        claim.ProviderId = providerId;
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task ReleaseAsync(BillingWriteClaim claim, CancellationToken cancellationToken)
    {
        db.BillingWriteClaims.Remove(claim);
        await db.SaveChangesAsync(cancellationToken);
    }
}

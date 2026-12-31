using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed class MaxioBillingWriteClaims(AppIdentityDbContext db)
{
    public async Task<MaxioBillingWrite?> TryAcquireAsync(string key, CancellationToken cancellationToken)
    {
        var claim = new MaxioBillingWrite { Key = key };
        db.MaxioBillingWrites.Add(claim);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return claim;
        }
        catch (Exception exception) when (exception is DbUpdateException
            || (exception is ArgumentException && db.Database.IsInMemory()))
        {
            db.Entry(claim).State = EntityState.Detached;
            if (await db.MaxioBillingWrites.AnyAsync(write => write.Key == key, cancellationToken))
            {
                return null;
            }

            throw;
        }
    }

    public async Task CompleteAsync(MaxioBillingWrite claim, int providerId, CancellationToken cancellationToken)
    {
        claim.ProviderId = providerId;
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task ReleaseAsync(MaxioBillingWrite claim, CancellationToken cancellationToken)
    {
        db.MaxioBillingWrites.Remove(claim);
        await db.SaveChangesAsync(cancellationToken);
    }
}

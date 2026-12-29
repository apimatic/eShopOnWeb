using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class BillingWriteClaims(AppIdentityDbContext database)
{
    public async Task<BillingWriteClaim?> TryClaimAsync(string key, CancellationToken cancellationToken)
    {
        var claim = new BillingWriteClaim { Key = key, StartedAt = DateTimeOffset.UtcNow };
        database.BillingWriteClaims.Add(claim);
        try
        {
            await database.SaveChangesAsync(cancellationToken);
            return claim;
        }
        catch (Exception exception) when (exception is DbUpdateException ||
                                          (exception is ArgumentException && database.Database.IsInMemory()))
        {
            database.Entry(claim).State = EntityState.Detached;
            if (!await database.BillingWriteClaims.AnyAsync(c => c.Key == key, cancellationToken))
            {
                throw;
            }

            return null;
        }
    }

    public async Task CompleteAsync(BillingWriteClaim claim, int providerId, CancellationToken cancellationToken)
    {
        claim.ProviderId = providerId;
        await database.SaveChangesAsync(cancellationToken);
    }

    public async Task ReleaseAsync(BillingWriteClaim claim, CancellationToken cancellationToken)
    {
        database.BillingWriteClaims.Remove(claim);
        await database.SaveChangesAsync(cancellationToken);
    }
}

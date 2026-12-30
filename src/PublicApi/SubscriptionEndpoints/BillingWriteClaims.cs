using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class BillingWriteClaims(AppIdentityDbContext db)
{
    public async Task<BillingWriteClaim?> TryAcquireAsync(string id, CancellationToken cancellationToken)
    {
        var claim = new BillingWriteClaim { Id = id, ClaimedAt = DateTimeOffset.UtcNow };
        db.BillingWriteClaims.Add(claim);

        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return claim;
        }
        catch (Exception ex) when (ex is DbUpdateException || (ex is ArgumentException && db.Database.IsInMemory()))
        {
            db.Entry(claim).State = EntityState.Detached;
            if (await db.BillingWriteClaims.AnyAsync(row => row.Id == id, cancellationToken))
            {
                return null;
            }

            throw;
        }
    }

    public Task CompleteAsync(BillingWriteClaim claim, int maxioResourceId, CancellationToken cancellationToken)
    {
        claim.MaxioResourceId = maxioResourceId;
        return db.SaveChangesAsync(cancellationToken);
    }

    public async Task ReconcileAsync(string id, int maxioResourceId, CancellationToken cancellationToken)
    {
        var claim = await db.BillingWriteClaims.FindAsync([id], cancellationToken);
        if (claim is not null && claim.MaxioResourceId is null)
        {
            await CompleteAsync(claim, maxioResourceId, cancellationToken);
        }
    }

    public Task ReleaseAsync(BillingWriteClaim claim, CancellationToken cancellationToken)
    {
        db.BillingWriteClaims.Remove(claim);
        return db.SaveChangesAsync(cancellationToken);
    }
}

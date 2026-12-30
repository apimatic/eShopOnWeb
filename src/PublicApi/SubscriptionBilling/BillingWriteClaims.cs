using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

internal sealed class BillingWriteClaims(AppIdentityDbContext database)
{
    public async Task<BillingWriteClaim?> TryClaimAsync(string key, string reference, CancellationToken ct)
    {
        var claim = new BillingWriteClaim { Key = key, Reference = reference, ClaimedAt = DateTimeOffset.UtcNow };
        database.BillingWriteClaims.Add(claim);
        try
        {
            await database.SaveChangesAsync(ct);
            return claim;
        }
        catch (Exception ex) when (ex is DbUpdateException || (ex is ArgumentException && database.Database.IsInMemory()))
        {
            database.Entry(claim).State = EntityState.Detached;
            if (await database.BillingWriteClaims.AnyAsync(existing => existing.Key == key, ct))
            {
                return null;
            }
            throw;
        }
    }

    public async Task CompleteAsync(BillingWriteClaim claim, int providerId, CancellationToken ct)
    {
        claim.ProviderId = providerId;
        await database.SaveChangesAsync(ct);
    }

    public async Task RecordReconciledAsync(string key, int providerId, CancellationToken ct)
    {
        var claim = await database.BillingWriteClaims.FindAsync([key], ct);
        if (claim is { ProviderId: null })
        {
            await CompleteAsync(claim, providerId, ct);
        }
    }

    public async Task ReleaseAsync(BillingWriteClaim claim, CancellationToken ct)
    {
        database.BillingWriteClaims.Remove(claim);
        await database.SaveChangesAsync(ct);
    }
}

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed class BillingWriteClaims(CatalogContext database)
{
    internal async Task<BillingWriteClaim?> TryClaimAsync(string key, string reference, CancellationToken cancellationToken)
    {
        var claim = new BillingWriteClaim { Key = key, Reference = reference, StartedAt = DateTimeOffset.UtcNow };
        database.BillingWriteClaims.Add(claim);
        try
        {
            await database.SaveChangesAsync(cancellationToken);
            return claim;
        }
        catch (Exception exception) when (exception is DbUpdateException ||
                                          exception is ArgumentException && database.Database.IsInMemory())
        {
            // Verify that a competing claim exists before treating a save error as contention.
            database.Entry(claim).State = EntityState.Detached;
            if (!await database.BillingWriteClaims.AnyAsync(existing => existing.Key == key, cancellationToken))
            {
                throw;
            }

            return null;
        }
    }

    internal Task CompleteAsync(BillingWriteClaim claim, int providerId, CancellationToken cancellationToken)
    {
        claim.ProviderId = providerId;
        return database.SaveChangesAsync(cancellationToken);
    }

    internal Task ReleaseAsync(BillingWriteClaim claim, CancellationToken cancellationToken)
    {
        database.BillingWriteClaims.Remove(claim);
        return database.SaveChangesAsync(cancellationToken);
    }
}

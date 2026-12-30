using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class BillingWriteClaims(CatalogContext database)
{
    internal async Task<BillingWriteClaim?> TryClaimAsync(string key, string reference, CancellationToken cancellationToken)
    {
        var claim = new BillingWriteClaim { Id = key, Reference = reference, CreatedAt = DateTimeOffset.UtcNow };
        var entry = database.Add(claim);
        try
        {
            await database.SaveChangesAsync(cancellationToken);
            return claim;
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
        {
            entry.State = EntityState.Detached;
            return null;
        }
        catch (ArgumentException) when (database.Database.IsInMemory())
        {
            // EF's in-memory provider inserts into a dictionary keyed by the primary key.
            entry.State = EntityState.Detached;
            return null;
        }
    }

    internal Task ReleaseAsync(BillingWriteClaim claim, CancellationToken cancellationToken)
    {
        database.Remove(claim);
        return database.SaveChangesAsync(cancellationToken);
    }

    internal Task CompleteAsync(BillingWriteClaim claim, int providerId, CancellationToken cancellationToken)
    {
        claim.ProviderId = providerId;
        return database.SaveChangesAsync(cancellationToken);
    }

    internal async Task RecordRecoveryAsync(string key, int providerId, CancellationToken cancellationToken)
    {
        var claim = await database.Set<BillingWriteClaim>().FindAsync([key], cancellationToken);
        if (claim is { ProviderId: null })
        {
            await CompleteAsync(claim, providerId, cancellationToken);
        }
    }
}

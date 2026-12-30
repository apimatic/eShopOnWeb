using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Microsoft.eShopWeb.Infrastructure.Data;

public sealed class BillingClaimStore(CatalogContext context)
{
    // A fresh provider lookup must precede every claim, including takeover after a crash.
    public async Task<BillingClaim?> TryClaimAsync(string id, CancellationToken cancellationToken)
    {
        var claim = await context.BillingClaims.FindAsync(new object[] { id }, cancellationToken);
        if (claim == null)
        {
            claim = new BillingClaim { Id = id };
            context.BillingClaims.Add(claim);
        }
        else
        {
            if (claim.ProviderId != null || claim.StartedAt > DateTimeOffset.UtcNow.AddMinutes(-5))
                return null;

            // Attempt is a concurrency token. Only one request can replace a stale attempt.
            claim.Attempt = Guid.NewGuid();
            claim.StartedAt = DateTimeOffset.UtcNow;
        }

        try
        {
            await context.SaveChangesAsync(cancellationToken);
            return claim;
        }
        catch (DbUpdateConcurrencyException)
        {
            // Another request acquired the expired claim.
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
        {
            // SQL Server rejected a duplicate key.
        }
        catch (ArgumentException) when (context.Database.IsInMemory())
        {
            // The in-memory provider rejects duplicate primary keys with ArgumentException.
        }

        context.Entry(claim).State = EntityState.Detached;
        return null;
    }

    public Task CompleteAsync(BillingClaim claim, int providerId, CancellationToken cancellationToken)
    {
        claim.ProviderId = providerId;
        return context.SaveChangesAsync(cancellationToken);
    }

    public Task ReleaseAsync(BillingClaim claim, CancellationToken cancellationToken)
    {
        context.BillingClaims.Remove(claim);
        return context.SaveChangesAsync(cancellationToken);
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class BillingClaims(CatalogContext catalog)
{
    public async Task<(BillingWriteClaim? Claim, bool Completed)> TryClaimAsync(int siteId, string reference,
        CancellationToken cancellationToken)
    {
        var claim = new BillingWriteClaim { SiteId = siteId, Reference = reference, CreatedAt = DateTimeOffset.UtcNow };
        catalog.BillingWriteClaims.Add(claim);
        try
        {
            await catalog.SaveChangesAsync(cancellationToken);
            return (claim, false);
        }
        catch (Exception exception) when (exception is DbUpdateException or ArgumentException)
        {
            // SQL Server and EF's in-memory store report key collisions differently.
            catalog.Entry(claim).State = EntityState.Detached;
            var existing = await catalog.BillingWriteClaims.AsNoTracking().SingleOrDefaultAsync(
                entry => entry.SiteId == siteId && entry.Reference == reference, cancellationToken);
            if (existing is not null)
            {
                return (null, existing.ProviderId.HasValue);
            }

            throw;
        }
    }

    public async Task RecordExistingAsync(int siteId, string reference, int providerId, CancellationToken cancellationToken)
    {
        var claim = await catalog.BillingWriteClaims.FindAsync([siteId, reference], cancellationToken);
        if (claim is { ProviderId: null })
        {
            await CompleteAsync(claim, providerId, cancellationToken);
        }
    }

    public async Task ReconcileAsync(int siteId, string prefix, IReadOnlyDictionary<string, int> found,
        CancellationToken cancellationToken)
    {
        var pending = await catalog.BillingWriteClaims
            .Where(claim => claim.SiteId == siteId && claim.ProviderId == null && claim.Reference.StartsWith(prefix))
            .ToListAsync(cancellationToken);
        foreach (var claim in pending)
        {
            if (found.TryGetValue(claim.Reference, out var providerId))
            {
                claim.ProviderId = providerId;
            }
        }

        await catalog.SaveChangesAsync(cancellationToken);
    }

    public Task CompleteAsync(BillingWriteClaim claim, int providerId, CancellationToken cancellationToken)
    {
        claim.ProviderId = providerId;
        return catalog.SaveChangesAsync(cancellationToken);
    }

    public Task ReleaseAsync(BillingWriteClaim claim, CancellationToken cancellationToken)
    {
        catalog.BillingWriteClaims.Remove(claim);
        return catalog.SaveChangesAsync(cancellationToken);
    }
}

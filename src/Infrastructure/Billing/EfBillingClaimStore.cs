using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Claims kept in the catalog database. Every operation uses its own context, so a refused insert leaves
/// nothing tracked behind and claims are saved independently of the request's other work.
/// </summary>
public class EfBillingClaimStore : IBillingClaimStore
{
    private readonly IServiceScopeFactory _scopes;

    public EfBillingClaimStore(IServiceScopeFactory scopes)
    {
        _scopes = scopes;
    }

    public async Task<bool> TryAddAsync(BillingClaim claim, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var scope = _scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
                db.BillingClaims.Add(claim);
                await db.SaveChangesAsync(cancellationToken);
                return true;
            }
            // SQL Server reports a duplicate key as DbUpdateException, the in-memory provider as ArgumentException.
            catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
            {
                if (await GetAsync(claim.Key, cancellationToken) is not null)
                {
                    return false;
                }

                // No claim there: either it was just released (try once more) or the failure is something else.
                if (attempt > 1)
                {
                    throw;
                }
            }
        }
    }

    public async Task<BillingClaim?> GetAsync(string key, CancellationToken cancellationToken)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        return await db.BillingClaims.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Key == key, cancellationToken);
    }

    public async Task<IReadOnlyList<BillingClaim>> ListByKeyPrefixAsync(string keyPrefix,
        CancellationToken cancellationToken)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        return await db.BillingClaims.AsNoTracking()
            .Where(c => c.Key.StartsWith(keyPrefix))
            .ToListAsync(cancellationToken);
    }

    public Task<bool> TryUpdateAsync(BillingClaim claim, string expectedReference,
        CancellationToken cancellationToken) =>
        TrySaveAsync(claim, expectedReference, EntityState.Modified, cancellationToken);

    public Task<bool> TryRemoveAsync(BillingClaim claim, CancellationToken cancellationToken) =>
        TrySaveAsync(claim, claim.Reference, EntityState.Deleted, cancellationToken);

    private async Task<bool> TrySaveAsync(BillingClaim claim, string expectedReference, EntityState change,
        CancellationToken cancellationToken)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();

        var entry = db.Attach(claim);
        entry.State = change;
        entry.Property(c => c.Reference).OriginalValue = expectedReference;

        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            return false;
        }
    }
}

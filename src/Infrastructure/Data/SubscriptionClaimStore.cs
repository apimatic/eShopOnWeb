using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>
/// Each operation uses its own context: a refused insert must not stay tracked and be replayed by
/// a later save.
/// </summary>
public class SubscriptionClaimStore : ISubscriptionClaimStore
{
    private readonly DbContextOptions<CatalogContext> _options;

    public SubscriptionClaimStore(DbContextOptions<CatalogContext> options)
    {
        _options = options;
    }

    public async Task<bool> TryAddAsync(SubscriptionClaim claim, CancellationToken cancellationToken)
    {
        // Spares EF from logging an error each time a waiting request finds the claim taken. It does
        // not decide anything: two callers can both pass it, and the primary key refuses the second.
        if (await FindAsync(claim.Key, cancellationToken) is not null)
        {
            return false;
        }

        await using var context = new CatalogContext(_options);
        context.SubscriptionClaims.Add(claim);
        try
        {
            await context.SaveChangesAsync(cancellationToken);
            return true;
        }
        // SQL Server reports a duplicate key as DbUpdateException, the in-memory provider as ArgumentException.
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
        {
            if (await FindAsync(claim.Key, cancellationToken) is null)
            {
                throw;
            }

            return false;
        }
    }

    public async Task<SubscriptionClaim?> FindAsync(string key, CancellationToken cancellationToken)
    {
        await using var context = new CatalogContext(_options);
        return await context.SubscriptionClaims.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Key == key, cancellationToken);
    }

    public async Task<bool> TryUpdateAsync(SubscriptionClaim claim, Guid expectedVersion,
        CancellationToken cancellationToken)
    {
        await using var context = new CatalogContext(_options);
        var entry = context.SubscriptionClaims.Update(claim);
        entry.Property(c => c.Version).OriginalValue = expectedVersion;
        return await TrySaveAsync(context, cancellationToken);
    }

    public async Task<bool> TryRemoveAsync(SubscriptionClaim claim, CancellationToken cancellationToken)
    {
        await using var context = new CatalogContext(_options);
        context.SubscriptionClaims.Remove(claim);
        return await TrySaveAsync(context, cancellationToken);
    }

    private static async Task<bool> TrySaveAsync(CatalogContext context, CancellationToken cancellationToken)
    {
        try
        {
            await context.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            return false;
        }
    }
}

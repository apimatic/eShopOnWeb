using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>
/// Stores subscription claims. Each operation uses its own context, so that a refused insert leaves
/// nothing tracked behind to poison the next save.
/// </summary>
public class SubscriptionClaimStore : ISubscriptionClaimStore
{
    private readonly DbContextOptions<CatalogContext> _options;

    public SubscriptionClaimStore(DbContextOptions<CatalogContext> options)
    {
        // A refused claim is how a concurrent request is stopped, so EF must not report it as an error.
        // A real store failure still throws.
        _options = new DbContextOptionsBuilder<CatalogContext>(options)
            .ConfigureWarnings(warnings => warnings.Log(
                (CoreEventId.SaveChangesFailed, LogLevel.Debug),
                (RelationalEventId.CommandError, LogLevel.Debug)))
            .Options;
    }

    public async Task<bool> TryAddAsync(SubscriptionClaim claim, CancellationToken cancellationToken)
    {
        await using var context = new CatalogContext(_options);
        context.SubscriptionClaims.Add(claim);
        try
        {
            await context.SaveChangesAsync(cancellationToken);
            return true;
        }
        // Only a duplicate key means "taken"; any other failure of the store must surface. The row is
        // not read back to decide, because its owner may release it at any moment.
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
        {
            return false;
        }
        // The in-memory provider reports a duplicate key this way.
        catch (ArgumentException) when (context.Database.IsInMemory())
        {
            return false;
        }
    }

    public async Task<SubscriptionClaim?> FindAsync(string shopperReference, CancellationToken cancellationToken)
    {
        await using var context = new CatalogContext(_options);
        return await context.SubscriptionClaims
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.ShopperReference == shopperReference, cancellationToken);
    }

    public async Task<bool> TryUpdateAsync(SubscriptionClaim claim, CancellationToken cancellationToken)
    {
        await using var context = new CatalogContext(_options);
        context.SubscriptionClaims.Update(claim);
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

    public async Task<bool> TryRemoveAsync(string shopperReference, Guid token, CancellationToken cancellationToken)
    {
        await using var context = new CatalogContext(_options);
        var claim = await context.SubscriptionClaims
            .FirstOrDefaultAsync(c => c.ShopperReference == shopperReference, cancellationToken);
        if (claim is null || claim.Token != token)
        {
            return false;
        }

        context.SubscriptionClaims.Remove(claim);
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

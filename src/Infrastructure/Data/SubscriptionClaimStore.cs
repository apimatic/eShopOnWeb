using System;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>
/// Claims are written through a short-lived context of their own, so each operation commits on its own
/// and a refused insert leaves nothing tracked in the request's context.
/// </summary>
public class SubscriptionClaimStore : ISubscriptionClaimStore
{
    private readonly DbContextOptions<CatalogContext> _options;

    public SubscriptionClaimStore(DbContextOptions<CatalogContext> options)
    {
        _options = options;
    }

    public async Task<bool> TryAddAsync(SubscriptionClaim claim)
    {
        for (var attempt = 1; ; attempt++)
        {
            await using var context = new CatalogContext(_options);
            context.SubscriptionClaims.Add(claim);
            try
            {
                await context.SaveChangesAsync();
                return true;
            }
            // SQL Server reports a duplicate key as DbUpdateException, the in-memory provider as ArgumentException.
            catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
            {
                if (await FindAsync(claim.CustomerReference) is not null)
                {
                    return false;
                }

                // No row: either the holder has just released it, so inserting again will work,
                // or the store itself is failing, in which case give up.
                if (attempt == 3)
                {
                    throw;
                }
            }
        }
    }

    public async Task<SubscriptionClaim?> FindAsync(string customerReference)
    {
        await using var context = new CatalogContext(_options);
        return await context.SubscriptionClaims
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.CustomerReference == customerReference);
    }

    public async Task<bool> TryUpdateAsync(SubscriptionClaim claim)
    {
        await using var context = new CatalogContext(_options);
        context.SubscriptionClaims.Update(claim);
        return await TrySaveAsync(context);
    }

    public async Task<bool> TryTakeOverAsync(SubscriptionClaim claim, string planHandle, DateTimeOffset now)
    {
        await using var context = new CatalogContext(_options);
        // Attaching first records the current token as the value the row must still hold.
        context.SubscriptionClaims.Attach(claim);
        claim.TakeOver(planHandle, now);
        return await TrySaveAsync(context);
    }

    public async Task ReleaseAsync(SubscriptionClaim claim)
    {
        await using var context = new CatalogContext(_options);
        context.SubscriptionClaims.Remove(claim);
        await TrySaveAsync(context);
    }

    private static async Task<bool> TrySaveAsync(CatalogContext context)
    {
        try
        {
            await context.SaveChangesAsync();
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            return false;
        }
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>
/// Uses a new context for every operation. A refused insert or update stays tracked by the context that attempted it
/// and would make every later save on that context fail too.
/// </summary>
public class BillingClaimStore : IBillingClaimStore
{
    private readonly IServiceScopeFactory _scopeFactory;

    public BillingClaimStore(IServiceScopeFactory scopeFactory)
    {
        _scopeFactory = scopeFactory;
    }

    public async Task<bool> TryClaimAsync(BillingClaim claim, CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var context = scope.ServiceProvider.GetRequiredService<CatalogContext>();
            context.BillingClaims.Add(claim);
            await context.SaveChangesAsync(cancellationToken);
            return true;
        }
        // SQL Server reports a duplicate key as DbUpdateException, the in-memory provider as ArgumentException.
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
        {
            // Both types also cover other faults, which must not pass for "somebody else holds the claim".
            if (await FindAsync(claim.Key, cancellationToken) is null)
            {
                throw;
            }
            return false;
        }
    }

    public async Task<BillingClaim?> FindAsync(string key, CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        return await context.BillingClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, cancellationToken);
    }

    public Task<bool> TryUpdateAsync(BillingClaim claim, Action<BillingClaim> change, CancellationToken cancellationToken) =>
        TrySaveAsync(claim, _ => change(claim), cancellationToken);

    public Task<bool> TryReleaseAsync(BillingClaim claim, CancellationToken cancellationToken) =>
        TrySaveAsync(claim, context => context.BillingClaims.Remove(claim), cancellationToken);

    public async Task<IReadOnlyList<BillingClaim>> ListUnsettledAsync(DateTimeOffset updatedBefore, int limit, CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        return await context.BillingClaims.AsNoTracking()
            .Where(c => c.State != BillingClaimState.Completed && c.UpdatedAt < updatedBefore)
            .OrderBy(c => c.UpdatedAt)
            .Take(limit)
            .ToListAsync(cancellationToken);
    }

    private async Task<bool> TrySaveAsync(BillingClaim claim, Action<CatalogContext> change, CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        // Attaching first makes the version the claim was read with the one the store has to match.
        context.BillingClaims.Attach(claim);
        change(context);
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

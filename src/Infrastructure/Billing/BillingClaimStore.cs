using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Keeps billing claims in the catalog database. Each operation uses its own <see cref="CatalogContext"/>: a context whose
/// save was refused keeps the refused entity and would fail its next save as well.
/// </summary>
public class BillingClaimStore : IBillingClaimStore
{
    private readonly IServiceScopeFactory _scopeFactory;

    public BillingClaimStore(IServiceScopeFactory scopeFactory)
    {
        _scopeFactory = scopeFactory;
    }

    public async Task<bool> TryAddAsync(BillingClaim claim, CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var context = scope.ServiceProvider.GetRequiredService<CatalogContext>();
            context.BillingClaims.Add(claim);
            await context.SaveChangesAsync(cancellationToken);
            return true;
        }
        // A duplicate primary key: SQL Server raises the first, the in-memory provider the second.
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
        {
            if (await GetAsync(claim.Key, cancellationToken) == null)
            {
                throw;
            }

            return false;
        }
    }

    public async Task<BillingClaim?> GetAsync(string key, CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        return await context.BillingClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, cancellationToken);
    }

    public async Task<IReadOnlyList<BillingClaim>> GetUnsettledAsync(string subscriberReference, CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        return await context.BillingClaims.AsNoTracking()
            .Where(c => c.SubscriberReference == subscriberReference && c.State != BillingClaimState.Completed)
            .ToListAsync(cancellationToken);
    }

    public Task<BillingClaim?> TryUpdateAsync(BillingClaim claim, Action<BillingClaim> change, CancellationToken cancellationToken)
        => TryChangeAsync(claim, (_, stored) => change(stored), cancellationToken);

    public async Task<bool> TryRemoveAsync(BillingClaim claim, CancellationToken cancellationToken)
        => await TryChangeAsync(claim, (context, stored) => context.BillingClaims.Remove(stored), cancellationToken) != null;

    private async Task<BillingClaim?> TryChangeAsync(BillingClaim claim, Action<CatalogContext, BillingClaim> change, CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var stored = await context.BillingClaims.FirstOrDefaultAsync(c => c.Key == claim.Key, cancellationToken);
        if (stored == null || stored.Version != claim.Version)
        {
            return null;
        }

        change(context, stored);
        try
        {
            await context.SaveChangesAsync(cancellationToken);
            return stored;
        }
        catch (DbUpdateConcurrencyException)
        {
            return null;
        }
    }
}

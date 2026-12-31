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
/// Keeps billing claims in the catalog database. Each operation uses its own context: a refused insert would
/// otherwise stay tracked and fail every later save of the request.
/// </summary>
public class BillingClaimStore : IBillingClaimStore
{
    private readonly IServiceScopeFactory _scopes;

    public BillingClaimStore(IServiceScopeFactory scopes)
    {
        _scopes = scopes;
    }

    public async Task<bool> TryClaimAsync(BillingClaim claim, CancellationToken cancellationToken)
    {
        // Only to avoid pointless failed inserts, which EF logs as errors, while a duplicate request waits.
        // What refuses a second claim is the primary key, below.
        if (await GetAsync(claim.Id, cancellationToken) != null)
        {
            return false;
        }

        using var scope = _scopes.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        context.BillingClaims.Add(claim);
        try
        {
            await context.SaveChangesAsync(cancellationToken);
            return true;
        }
        // A duplicate key is a DbUpdateException on SQL Server and an ArgumentException on the in-memory provider.
        // Neither says so exactly, so confirm that the row is there; anything else is a real failure.
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
        {
            if (await GetAsync(claim.Id, cancellationToken) == null)
            {
                throw;
            }
            return false;
        }
    }

    public async Task<BillingClaim?> GetAsync(string id, CancellationToken cancellationToken)
    {
        using var scope = _scopes.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        return await context.BillingClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, cancellationToken);
    }

    public async Task<bool> TryUpdateAsync(BillingClaim claim, Action<BillingClaim> change, CancellationToken cancellationToken)
    {
        using var scope = _scopes.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        context.BillingClaims.Attach(claim);
        change(claim);
        return await TrySaveAsync(context, cancellationToken);
    }

    public async Task<bool> TryReleaseAsync(BillingClaim claim, CancellationToken cancellationToken)
    {
        using var scope = _scopes.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        context.BillingClaims.Remove(claim);
        return await TrySaveAsync(context, cancellationToken);
    }

    public async Task<IReadOnlyList<BillingClaim>> ListUnsettledAsync(string scope, DateTimeOffset now, int limit, CancellationToken cancellationToken)
    {
        using var serviceScope = _scopes.CreateScope();
        var context = serviceScope.ServiceProvider.GetRequiredService<CatalogContext>();
        return await context.BillingClaims.AsNoTracking()
            .Where(c => c.Scope == scope && c.State != BillingClaimState.Completed && c.ExpiresAt <= now)
            .OrderBy(c => c.ExpiresAt)
            .Take(limit)
            .ToListAsync(cancellationToken);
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

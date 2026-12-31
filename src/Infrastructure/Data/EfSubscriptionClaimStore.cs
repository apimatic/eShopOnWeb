using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>
/// Stores subscription claims in <see cref="CatalogContext"/>. Every call uses its own context, so a
/// refused insert leaves nothing tracked behind and other callers' changes are always visible.
/// </summary>
public class EfSubscriptionClaimStore : ISubscriptionClaimStore
{
    private readonly IServiceScopeFactory _scopeFactory;

    public EfSubscriptionClaimStore(IServiceScopeFactory scopeFactory)
    {
        _scopeFactory = scopeFactory;
    }

    public async Task<bool> TryAddAsync(SubscriptionClaim claim, CancellationToken cancellationToken)
    {
        // Only spares the common double-click an insert that EF would log as an error. The guard
        // against two callers is the primary key below, not this read.
        if (await GetAsync(claim.ClaimKey, cancellationToken) is not null)
        {
            return false;
        }

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await WithContextAsync(async context =>
                {
                    context.SubscriptionClaims.Add(claim);
                    return await context.SaveChangesAsync(cancellationToken);
                });
                return true;
            }
            // A duplicate primary key: DbUpdateException on SQL Server, ArgumentException in memory.
            catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
            {
                if (await GetAsync(claim.ClaimKey, cancellationToken) is not null)
                {
                    return false;
                }

                // The other claim was released in the meantime, or the failure was something else.
                if (attempt == 3)
                {
                    throw;
                }
            }
        }
    }

    public Task<SubscriptionClaim?> GetAsync(string claimKey, CancellationToken cancellationToken) =>
        WithContextAsync(context => context.SubscriptionClaims
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.ClaimKey == claimKey, cancellationToken));

    public Task<bool> TryUpdateAsync(SubscriptionClaim claim, Guid expectedVersion, CancellationToken cancellationToken) =>
        WithContextAsync(async context =>
        {
            var entry = context.SubscriptionClaims.Update(claim);
            entry.Property(c => c.Version).OriginalValue = expectedVersion;
            try
            {
                await context.SaveChangesAsync(cancellationToken);
                return true;
            }
            catch (DbUpdateConcurrencyException)
            {
                return false;
            }
        });

    public Task ReleaseAsync(SubscriptionClaim claim, CancellationToken cancellationToken) =>
        WithContextAsync(async context =>
        {
            context.SubscriptionClaims.Remove(claim);
            try
            {
                await context.SaveChangesAsync(cancellationToken);
                return true;
            }
            catch (DbUpdateConcurrencyException)
            {
                // Someone else took the claim over or already removed it; it is no longer ours.
                return false;
            }
        });

    private async Task<T> WithContextAsync<T>(Func<CatalogContext, Task<T>> action)
    {
        using var scope = _scopeFactory.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<CatalogContext>());
    }
}

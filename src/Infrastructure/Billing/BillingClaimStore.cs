using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Persists <see cref="BillingClaim"/>s. Each operation uses its own context: claims must be committed on their own,
/// before the provider is called, and a refused insert must not linger in a shared change tracker.
/// </summary>
internal sealed class BillingClaimStore(IServiceScopeFactory scopeFactory, TimeProvider clock)
{
    private const int SqlUniqueIndexViolation = 2601;
    private const int SqlPrimaryKeyViolation = 2627;

    /// <summary>Longer than any request that holds a claim can run, so a live holder is never displaced.</summary>
    internal static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);

    private static readonly TimeSpan _pollInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Takes the claim, waiting up to <paramref name="patience"/> while someone else holds it.
    /// Returns null when it is still held after that.
    /// </summary>
    public async Task<BillingClaim?> AcquireAsync(string id, BillingClaimKind kind, TimeSpan patience, CancellationToken cancellationToken)
    {
        var giveUpAt = clock.GetUtcNow() + patience;

        while (true)
        {
            var now = clock.GetUtcNow();
            var claim = await FindAsync(id);

            if (claim is null)
            {
                claim = new BillingClaim(id, kind, now, Lease);
                if (await TryInsertAsync(claim))
                {
                    return claim;
                }
            }
            else if (!claim.IsHeld(now) && await TryUpdateAsync(claim, c => c.TakeOver(now, Lease)))
            {
                return claim;
            }

            if (now >= giveUpAt || cancellationToken.IsCancellationRequested)
            {
                return null;
            }

            await Task.Delay(_pollInterval, clock, CancellationToken.None);
        }
    }

    /// <summary>Applies a change to a claim this caller read. False when someone else changed it first.</summary>
    public async Task<bool> TryUpdateAsync(BillingClaim claim, Action<BillingClaim> change)
    {
        using var scope = scopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        context.BillingClaims.Attach(claim);
        change(claim);

        return await TrySaveAsync(context);
    }

    /// <summary>Gives up a claim whose create did not happen. A no-op when someone else took it over.</summary>
    public async Task ReleaseAsync(BillingClaim claim)
    {
        using var scope = scopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        context.BillingClaims.Remove(claim);

        await TrySaveAsync(context);
    }

    /// <summary>Claims whose outcome is unknown or whose holder died.</summary>
    public async Task<List<BillingClaim>> ListAbandonedAsync(int max, CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var now = clock.GetUtcNow();

        return await context.BillingClaims.AsNoTracking()
            .Where(c => c.Status == BillingClaimStatus.Unknown
                || (c.Status == BillingClaimStatus.Pending && c.LeaseExpiresAt <= now))
            .OrderBy(c => c.LeaseExpiresAt)
            .Take(max)
            .ToListAsync(cancellationToken);
    }

    public async Task<BillingClaim?> FindAsync(string id)
    {
        using var scope = scopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<CatalogContext>();

        return await context.BillingClaims.AsNoTracking().SingleOrDefaultAsync(c => c.Id == id);
    }

    private async Task<bool> TryInsertAsync(BillingClaim claim)
    {
        using var scope = scopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        context.BillingClaims.Add(claim);

        try
        {
            await context.SaveChangesAsync();
            return true;
        }
        catch (DbUpdateException ex) when (IsDuplicateKey(ex))
        {
            return false;
        }
        catch (ArgumentException) when (context.Database.IsInMemory())
        {
            // The in-memory provider reports a duplicate primary key this way.
            return false;
        }
    }

    /// <remarks>
    /// Kept out of the caller so that Microsoft.Data.SqlClient is only loaded once SQL Server raised an error:
    /// AddEndpoints() reflects over every loaded assembly and cannot read that one, which would break any
    /// further host started in the same process.
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IsDuplicateKey(DbUpdateException ex) =>
        ex.InnerException is SqlException { Number: SqlPrimaryKeyViolation or SqlUniqueIndexViolation };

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

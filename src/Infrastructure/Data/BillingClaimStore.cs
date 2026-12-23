using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>
/// Each call uses a context of its own: a claim must be committed by itself, before anything else happens, and a
/// refused insert would stay tracked and poison later saves on a shared context.
/// </summary>
public class BillingClaimStore : IBillingClaimStore
{
    private const int SqlUniqueConstraintViolation = 2627;
    private const int SqlUniqueIndexViolation = 2601;

    private readonly IServiceScopeFactory _scopeFactory;

    public BillingClaimStore(IServiceScopeFactory scopeFactory)
    {
        _scopeFactory = scopeFactory;
    }

    public async Task<BillingClaim?> TryAcquireAsync(BillingClaimKind kind, string reference, DateTimeOffset expiresAt,
        CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<CatalogContext>();

        // Only spares waiting requests a failed insert, which EF logs as an error. The primary key is the guard.
        var id = BillingClaim.KeyFor(kind, reference);
        if (await context.BillingClaims.AsNoTracking().AnyAsync(c => c.Id == id, cancellationToken))
        {
            return null;
        }

        var claim = new BillingClaim(kind, reference, expiresAt);
        context.BillingClaims.Add(claim);
        try
        {
            await context.SaveChangesAsync(cancellationToken);
            return claim;
        }
        catch (Exception ex) when (IsDuplicateKey(ex))
        {
            return null;
        }
    }

    public async Task<BillingClaim?> FindAsync(BillingClaimKind kind, string reference, CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var id = BillingClaim.KeyFor(kind, reference);
        return await context.BillingClaims.AsNoTracking().SingleOrDefaultAsync(c => c.Id == id, cancellationToken);
    }

    public Task<bool> TryUpdateAsync(BillingClaim claim, BillingClaimStatus status, DateTimeOffset expiresAt,
        CancellationToken cancellationToken) =>
        TrySaveAsync(claim, context =>
        {
            context.BillingClaims.Attach(claim); // Remembers the version we read, before it changes below.
            claim.ChangeStatus(status, expiresAt);
        }, cancellationToken);

    public Task<bool> TryReleaseAsync(BillingClaim claim, CancellationToken cancellationToken) =>
        TrySaveAsync(claim, context => context.BillingClaims.Remove(claim), cancellationToken);

    public async Task<IReadOnlyList<BillingClaim>> ListAbandonedAsync(DateTimeOffset now, int limit,
        CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        return await context.BillingClaims.AsNoTracking()
            .Where(c => c.Status != BillingClaimStatus.Completed && c.ExpiresAt <= now)
            .OrderBy(c => c.ExpiresAt)
            .Take(limit)
            .ToListAsync(cancellationToken);
    }

    private async Task<bool> TrySaveAsync(BillingClaim claim, Action<CatalogContext> change, CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<CatalogContext>();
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

    /// <summary>The in-memory provider reports a duplicate key as a bare <see cref="ArgumentException"/>.</summary>
    private static bool IsDuplicateKey(Exception ex) =>
        ex is ArgumentException
        || (ex is DbUpdateException { InnerException: { } inner } && IsSqlServerDuplicateKey(inner));

    /// <summary>
    /// Kept apart so that the SQL Server client is loaded only when SQL Server is in use: once loaded, the assembly
    /// scan in AddEndpoints() fails on it, which breaks starting a second host in the same process, as tests do.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IsSqlServerDuplicateKey(Exception ex) =>
        ex is SqlException { Number: SqlUniqueConstraintViolation or SqlUniqueIndexViolation };
}

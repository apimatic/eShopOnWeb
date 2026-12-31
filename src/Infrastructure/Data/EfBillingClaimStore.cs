using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>
/// Keeps billing claims in the shop's database. The primary key decides who gets a new claim and the
/// concurrency token decides who takes over an abandoned one, so this holds across processes.
/// </summary>
public class EfBillingClaimStore : IBillingClaimStore
{
    private readonly CatalogContext _dbContext;
    private readonly TimeProvider _clock;

    public EfBillingClaimStore(CatalogContext dbContext, TimeProvider clock)
    {
        _dbContext = dbContext;
        _clock = clock;
    }

    public async Task<BillingClaim?> TryAcquireAsync(string reference, BillingClaimKind kind)
    {
        var claim = new BillingClaim(reference, kind, _clock.GetUtcNow());
        _dbContext.BillingClaims.Add(claim);
        try
        {
            await _dbContext.SaveChangesAsync();
            return claim;
        }
        catch (Exception ex) when (IsDuplicateKey(ex))
        {
            Forget(claim);
            return await TryTakeOverAsync(reference);
        }
        finally
        {
            Forget(claim);
        }
    }

    public async Task<BillingClaimState?> GetStateAsync(string reference, CancellationToken cancellationToken) =>
        await _dbContext.BillingClaims.AsNoTracking()
            .Where(c => c.Reference == reference)
            .Select(c => (BillingClaimState?)c.State)
            .FirstOrDefaultAsync(cancellationToken);

    public async Task<IReadOnlyList<BillingClaim>> ListUnsettledAsync(int max, CancellationToken cancellationToken)
    {
        var now = _clock.GetUtcNow();
        return await _dbContext.BillingClaims.AsNoTracking()
            .Where(c => c.State == BillingClaimState.Unknown
                || (c.State == BillingClaimState.Pending && c.LeaseExpiresAt <= now))
            .OrderBy(c => c.LeaseExpiresAt)
            .Take(max)
            .ToListAsync(cancellationToken);
    }

    public Task CompleteAsync(BillingClaim claim, long providerId) =>
        ChangeAsync(claim, () => claim.Complete(providerId, _clock.GetUtcNow()));

    public Task MarkUnknownAsync(BillingClaim claim) =>
        ChangeAsync(claim, () => claim.MarkUnknown(_clock.GetUtcNow()));

    public Task ReleaseAsync(BillingClaim claim) =>
        ChangeAsync(claim, () => _dbContext.BillingClaims.Remove(claim));

    private async Task<BillingClaim?> TryTakeOverAsync(string reference)
    {
        var claim = await _dbContext.BillingClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Reference == reference);
        var now = _clock.GetUtcNow();
        if (claim is null || !claim.IsLeaseExpired(now))
        {
            return null;
        }

        return await ChangeAsync(claim, () => claim.TakeOver(now)) ? claim : null;
    }

    /// <summary>Applies a change unless somebody else changed the claim first; returns whether it was applied.</summary>
    private async Task<bool> ChangeAsync(BillingClaim claim, Action change)
    {
        // Attaching before the change records the version the claim was read with.
        _dbContext.BillingClaims.Attach(claim);
        change();
        try
        {
            await _dbContext.SaveChangesAsync();
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            return false;
        }
        finally
        {
            Forget(claim);
        }
    }

    private void Forget(BillingClaim claim) => _dbContext.Entry(claim).State = EntityState.Detached;

    private static bool IsDuplicateKey(Exception exception) => exception switch
    {
        DbUpdateException { InnerException: DbException databaseError } => IsSqlServerDuplicateKey(databaseError),
        ArgumentException => true, // the in-memory provider
        _ => false
    };

    // Kept apart, and not inlined, so that SqlClient is only loaded once SQL Server has reported an error. Endpoint
    // discovery (AddEndpoints) reflects over every loaded assembly and cannot read SqlClient, so loading it earlier
    // would stop a second host in the same process, such as a test host, from starting.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IsSqlServerDuplicateKey(DbException exception) => exception is SqlException { Number: 2627 or 2601 };
}

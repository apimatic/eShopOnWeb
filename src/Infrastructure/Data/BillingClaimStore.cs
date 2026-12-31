using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <remarks>
/// Writes take no cancellation token: a save cancelled after it committed would leave a claim nobody knows
/// they hold. Every entity is detached again, so a refused save never leaks into the next one.
/// </remarks>
public class BillingClaimStore : IBillingClaimStore
{
    private readonly CatalogContext _dbContext;
    private readonly TimeProvider _timeProvider;

    public BillingClaimStore(CatalogContext dbContext, TimeProvider timeProvider)
    {
        _dbContext = dbContext;
        _timeProvider = timeProvider;
    }

    public async Task<bool> TryAcquireAsync(BillingClaim claim)
    {
        const int maxAttempts = 2;
        for (var attempt = 1; ; attempt++)
        {
            _dbContext.BillingClaims.Add(claim);
            try
            {
                await _dbContext.SaveChangesAsync();
                return true;
            }
            // A duplicate key is a DbUpdateException on SQL Server and an ArgumentException in memory.
            catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
            {
                _dbContext.Entry(claim).State = EntityState.Detached;
                if (await FindAsync(claim.Id, CancellationToken.None) is not null)
                {
                    return false;
                }

                // No such row: either its holder released it just now, which a second insert settles,
                // or the save failed for another reason, which must not pass for a duplicate.
                if (attempt == maxAttempts)
                {
                    throw;
                }
            }
            finally
            {
                _dbContext.Entry(claim).State = EntityState.Detached;
            }
        }
    }

    public Task<BillingClaim?> FindAsync(string id, CancellationToken cancellationToken) =>
        _dbContext.BillingClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, cancellationToken);

    public async Task<IReadOnlyList<BillingClaim>> ListOpenAsync(string ownerReference, CancellationToken cancellationToken) =>
        await _dbContext.BillingClaims.AsNoTracking()
            .Where(c => c.OwnerReference == ownerReference && c.Status != BillingClaimStatus.Completed)
            .OrderBy(c => c.Id)
            .ToListAsync(cancellationToken);

    public Task<bool> TrySetStatusAsync(BillingClaim claim, BillingClaimStatus status) =>
        TrySaveAsync(claim, () =>
        {
            _dbContext.BillingClaims.Attach(claim);
            claim.SetStatus(status, _timeProvider.GetUtcNow());
        });

    public Task<bool> TryReleaseAsync(BillingClaim claim) =>
        TrySaveAsync(claim, () => _dbContext.BillingClaims.Remove(claim));

    private async Task<bool> TrySaveAsync(BillingClaim claim, Action change)
    {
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
            _dbContext.Entry(claim).State = EntityState.Detached;
        }
    }
}

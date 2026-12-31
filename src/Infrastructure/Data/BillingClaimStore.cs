using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>
/// Keeps no claim tracked between calls, so every read sees the current row and a lost race leaves nothing
/// behind in the context.
/// </summary>
public class BillingClaimStore : IBillingClaimStore
{
    private readonly CatalogContext _dbContext;

    public BillingClaimStore(CatalogContext dbContext)
    {
        _dbContext = dbContext;
    }

    public Task<BillingClaim?> GetAsync(string key, CancellationToken cancellationToken = default) =>
        _dbContext.BillingClaims.AsNoTracking().SingleOrDefaultAsync(c => c.Key == key, cancellationToken);

    public async Task<bool> TryAddAsync(BillingClaim claim, CancellationToken cancellationToken = default)
    {
        var entry = _dbContext.BillingClaims.Add(claim);
        try
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
            return true;
        }
        // SQL Server reports a duplicate key as DbUpdateException, the in-memory provider as ArgumentException.
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
        {
            entry.State = EntityState.Detached;
            if (await GetAsync(claim.Key, cancellationToken) is null)
            {
                throw;
            }

            return false;
        }
        finally
        {
            entry.State = EntityState.Detached;
        }
    }

    public Task<bool> TryUpdateAsync(BillingClaim claim, Action<BillingClaim> change, CancellationToken cancellationToken = default) =>
        TrySaveAsync(claim, () => change(claim), cancellationToken);

    public Task<bool> TryRemoveAsync(BillingClaim claim, CancellationToken cancellationToken = default) =>
        TrySaveAsync(claim, () => _dbContext.BillingClaims.Remove(claim), cancellationToken);

    private async Task<bool> TrySaveAsync(BillingClaim claim, Action change, CancellationToken cancellationToken)
    {
        // Attached before the change, so the version it was read with is the one the database compares.
        var entry = _dbContext.BillingClaims.Attach(claim);
        try
        {
            change();
            await _dbContext.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            return false;
        }
        finally
        {
            entry.State = EntityState.Detached;
        }
    }
}

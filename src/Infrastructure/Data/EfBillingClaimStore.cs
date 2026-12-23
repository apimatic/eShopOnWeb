using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>
/// <see cref="IBillingClaimStore"/> on the catalog database. Nothing stays tracked after a call, so every
/// operation competes on the stored row (primary key for inserts, claim token for updates and deletes).
/// </summary>
public class EfBillingClaimStore : IBillingClaimStore
{
    private readonly CatalogContext _dbContext;

    public EfBillingClaimStore(CatalogContext dbContext)
    {
        _dbContext = dbContext;
    }

    public async Task<bool> TryClaimAsync(BillingClaim claim, CancellationToken cancellationToken)
    {
        var entry = _dbContext.BillingClaims.Add(claim);
        try
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (Exception ex) when (IsRefusedInsert(ex))
        {
            entry.State = EntityState.Detached;

            // A primary-key refusal leaves the winner's row in the store; any other save failure does not.
            // This read only classifies the failure — the refusal itself came from the key constraint.
            var refusedByExistingClaim = await _dbContext.BillingClaims
                .AsNoTracking()
                .AnyAsync(c => c.Reference == claim.Reference, cancellationToken);
            if (refusedByExistingClaim)
            {
                return false;
            }

            throw;
        }
        finally
        {
            entry.State = EntityState.Detached;
        }
    }

    public Task<BillingClaim?> FindAsync(string reference, CancellationToken cancellationToken) =>
        _dbContext.BillingClaims
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.Reference == reference, cancellationToken);

    public async Task<bool> TryUpdateAsync(BillingClaim claim, Action<BillingClaim> change, CancellationToken cancellationToken)
    {
        // Attach first so the claim token read earlier becomes the ORIGINAL value the update is guarded by.
        var entry = _dbContext.BillingClaims.Attach(claim);
        try
        {
            change(claim);
            entry.DetectChanges();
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

    public async Task ReleaseAsync(BillingClaim claim, CancellationToken cancellationToken)
    {
        var entry = _dbContext.BillingClaims.Attach(claim);
        try
        {
            entry.State = EntityState.Deleted;
            await _dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Already released, or taken over by another request: it is no longer ours to delete.
        }
        finally
        {
            entry.State = EntityState.Detached;
        }
    }

    /// <summary>
    /// What a store raises when an INSERT hits an existing primary key: <see cref="DbUpdateException"/> on a
    /// relational database; the in-memory provider surfaces the key collision as an
    /// <see cref="ArgumentException"/> (see BillingClaimStoreTests, which pins this).
    /// </summary>
    private static bool IsRefusedInsert(Exception exception) =>
        exception is DbUpdateException or ArgumentException;
}

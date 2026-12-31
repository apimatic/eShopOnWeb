using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Data;

public class BillingClaimStore : IBillingClaimStore
{
    private const int SqlPrimaryKeyViolation = 2627;
    private const int SqlUniqueIndexViolation = 2601;

    private readonly CatalogContext _dbContext;

    public BillingClaimStore(CatalogContext dbContext)
    {
        _dbContext = dbContext;
    }

    public Task<BillingClaim?> FindAsync(string reference) =>
        _dbContext.BillingClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Reference == reference);

    public async Task<bool> TryAddAsync(BillingClaim claim)
    {
        try
        {
            _dbContext.BillingClaims.Add(claim);
            await _dbContext.SaveChangesAsync();
            return true;
        }
        catch (DbUpdateException ex) when (!_dbContext.Database.IsInMemory() && IsSqlDuplicateKey(ex))
        {
            return false;
        }
        catch (ArgumentException) when (_dbContext.Database.IsInMemory())
        {
            // How the in-memory provider reports a duplicate primary key.
            return false;
        }
        finally
        {
            Detach(claim);
        }
    }

    public Task<bool> TryUpdateAsync(BillingClaim claim, Action<BillingClaim> change) =>
        TrySaveAsync(claim, () => change(claim));

    public Task<bool> TryRemoveAsync(BillingClaim claim) =>
        TrySaveAsync(claim, () => _dbContext.BillingClaims.Remove(claim));

    public async Task<IReadOnlyList<BillingClaim>> ListUnsettledAsync(DateTimeOffset pendingBefore, int maxCount) =>
        await _dbContext.BillingClaims.AsNoTracking()
            .Where(c => c.Status == BillingClaimStatus.Unknown
                || (c.Status == BillingClaimStatus.Pending && c.ClaimedAt < pendingBefore))
            .OrderBy(c => c.ClaimedAt)
            .Take(maxCount)
            .ToListAsync();

    private async Task<bool> TrySaveAsync(BillingClaim claim, Action change)
    {
        try
        {
            // Attaching first makes the version as read the one the store compares against.
            _dbContext.BillingClaims.Attach(claim);
            change();
            await _dbContext.SaveChangesAsync();
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            return false;
        }
        finally
        {
            Detach(claim);
        }
    }

    // Kept out of the caller so that SqlClient is only loaded when SQL Server is in use: endpoint discovery
    // reflects over all loaded assemblies and cannot cope with that one.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IsSqlDuplicateKey(DbUpdateException exception) =>
        exception.InnerException is SqlException { Number: SqlPrimaryKeyViolation or SqlUniqueIndexViolation };

    // A refused change must not be sent again by the next save on this context.
    private void Detach(BillingClaim claim) => _dbContext.Entry(claim).State = EntityState.Detached;
}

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

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>
/// Claims are never left tracked: the context lives as long as the request, while other requests change
/// the same rows, so every read must come from the database.
/// </summary>
public class EfBillingClaimStore : IBillingClaimStore
{
    private const int SqlDuplicateKey = 2627;
    private const int SqlDuplicateUniqueIndex = 2601;

    private readonly CatalogContext _dbContext;

    public EfBillingClaimStore(CatalogContext dbContext)
    {
        _dbContext = dbContext;
    }

    public async Task<BillingClaim?> TryClaimAsync(string reference, BillingClaimKind kind, DateTimeOffset leaseExpiresAt)
    {
        var claim = new BillingClaim(reference, kind, leaseExpiresAt);
        _dbContext.BillingClaims.Add(claim);
        try
        {
            await _dbContext.SaveChangesAsync();
            return claim;
        }
        catch (Exception ex) when (IsDuplicateKey(ex))
        {
            return null;
        }
        finally
        {
            Detach(claim);
        }
    }

    public Task<BillingClaim?> FindAsync(string reference, CancellationToken cancellationToken = default) =>
        _dbContext.BillingClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Reference == reference, cancellationToken);

    public Task<bool> TryTakeOverAsync(BillingClaim claim, DateTimeOffset leaseExpiresAt) =>
        SaveAsync(claim, () => claim.Renew(leaseExpiresAt));

    public Task<bool> CompleteAsync(BillingClaim claim, int providerId) =>
        SaveAsync(claim, () => claim.Complete(providerId));

    public Task<bool> MarkUnknownAsync(BillingClaim claim) =>
        SaveAsync(claim, claim.MarkUnknown);

    public Task<bool> ReleaseAsync(BillingClaim claim) =>
        SaveAsync(claim, () => _dbContext.BillingClaims.Remove(claim));

    public async Task<IReadOnlyList<BillingClaim>> ListUnsettledAsync(DateTimeOffset now, int maxCount, CancellationToken cancellationToken) =>
        await _dbContext.BillingClaims.AsNoTracking()
            .Where(c => c.Status == BillingClaimStatus.Unknown
                || (c.Status == BillingClaimStatus.Pending && c.LeaseExpiresAt <= now))
            .OrderBy(c => c.LeaseExpiresAt)
            .Take(maxCount)
            .ToListAsync(cancellationToken);

    private async Task<bool> SaveAsync(BillingClaim claim, Action change)
    {
        // Attaching first records the version we read as the one the database must still hold.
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
            Detach(claim);
        }
    }

    private bool IsDuplicateKey(Exception ex) =>
        _dbContext.Database.IsInMemory()
            ? ex is ArgumentException
            : IsSqlServerDuplicateKey(ex);

    // Kept apart so that Microsoft.Data.SqlClient is only loaded when SQL Server is in use. The endpoint
    // discovery at startup scans all loaded assemblies and fails on that one, so loading it needlessly
    // would stop any further host in the same process, such as the next integration test's, from starting.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IsSqlServerDuplicateKey(Exception ex) =>
        ex is DbUpdateException { InnerException: SqlException { Number: SqlDuplicateKey or SqlDuplicateUniqueIndex } };

    private void Detach(BillingClaim claim) => _dbContext.Entry(claim).State = EntityState.Detached;
}

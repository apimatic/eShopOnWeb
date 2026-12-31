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

public class BillingClaimStore : IBillingClaimStore
{
    private const int SqlUniqueConstraintViolation = 2627;
    private const int SqlUniqueIndexViolation = 2601;

    private readonly CatalogContext _dbContext;

    public BillingClaimStore(CatalogContext dbContext)
    {
        _dbContext = dbContext;
    }

    public async Task<bool> TryAddAsync(BillingClaim claim, CancellationToken cancellationToken)
    {
        Forget(claim.Id);
        _dbContext.BillingClaims.Add(claim);
        try
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (Exception ex) when (IsDuplicateKey(ex))
        {
            Forget(claim.Id);
            return false;
        }
        catch
        {
            Forget(claim.Id);
            throw;
        }
    }

    public async Task<BillingClaim?> FindAsync(string id, CancellationToken cancellationToken)
    {
        // A tracked copy would hide what another request has written since.
        Forget(id);
        return await _dbContext.BillingClaims.SingleOrDefaultAsync(c => c.Id == id, cancellationToken);
    }

    public Task<bool> TryUpdateAsync(BillingClaim claim, CancellationToken cancellationToken) =>
        TrySaveAsync(claim, cancellationToken);

    public Task<bool> TryRemoveAsync(BillingClaim claim, CancellationToken cancellationToken)
    {
        _dbContext.BillingClaims.Remove(claim);
        return TrySaveAsync(claim, cancellationToken);
    }

    public async Task<IReadOnlyList<BillingClaim>> ListUnknownAsync(string customerReference, CancellationToken cancellationToken) =>
        await _dbContext.BillingClaims
            .Where(c => c.CustomerReference == customerReference && c.Status == BillingClaimStatus.Unknown)
            .ToListAsync(cancellationToken);

    private async Task<bool> TrySaveAsync(BillingClaim claim, CancellationToken cancellationToken)
    {
        try
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            Forget(claim.Id);
            return false;
        }
        catch
        {
            Forget(claim.Id);
            throw;
        }
    }

    private void Forget(string id)
    {
        foreach (var entry in _dbContext.ChangeTracker.Entries<BillingClaim>().Where(e => e.Entity.Id == id).ToList())
        {
            entry.State = EntityState.Detached;
        }
    }

    private static bool IsDuplicateKey(Exception exception) => exception switch
    {
        DbUpdateException { InnerException: not null } ex => IsSqlDuplicateKey(ex.InnerException),
        // The in-memory provider reports a duplicate key as the dictionary's own exception.
        ArgumentException => true,
        _ => false
    };

    // Kept apart so that Microsoft.Data.SqlClient is loaded only when SQL Server is in use. Endpoint discovery
    // inspects every loaded assembly and cannot cope with that one, so loading it needlessly would break the
    // next host started in the same process (as test runs do).
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IsSqlDuplicateKey(Exception exception) =>
        exception is SqlException { Number: SqlUniqueConstraintViolation or SqlUniqueIndexViolation };
}

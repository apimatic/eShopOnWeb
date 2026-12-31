using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Data;

public class EfSubscriptionClaimStore : ISubscriptionClaimStore
{
    private readonly CatalogContext _dbContext;

    public EfSubscriptionClaimStore(CatalogContext dbContext)
    {
        _dbContext = dbContext;
    }

    public async Task<bool> TryAddAsync(SubscriptionClaim claim, CancellationToken cancellationToken)
    {
        var entry = _dbContext.Set<SubscriptionClaim>().Add(claim);
        try
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2627 or 2601 })
        {
            return false;
        }
        catch (ArgumentException)
        {
            // The in-memory provider reports a duplicate primary key this way.
            return false;
        }
        finally
        {
            entry.State = EntityState.Detached;
        }
    }

    public Task<SubscriptionClaim?> FindAsync(string userKey, CancellationToken cancellationToken) =>
        _dbContext.Set<SubscriptionClaim>()
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.UserKey == userKey, cancellationToken);

    public async Task<bool> TryUpdateAsync(SubscriptionClaim claim, Guid expectedVersion,
        CancellationToken cancellationToken)
    {
        var entry = _dbContext.Set<SubscriptionClaim>().Attach(claim);
        entry.State = EntityState.Modified;
        entry.Property(c => c.Version).OriginalValue = expectedVersion;
        try
        {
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

    public async Task ReleaseAsync(SubscriptionClaim claim, CancellationToken cancellationToken)
    {
        var entry = _dbContext.Set<SubscriptionClaim>().Remove(claim);
        try
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Another request took the claim over; it is theirs to release.
        }
        finally
        {
            entry.State = EntityState.Detached;
        }
    }
}

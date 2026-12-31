using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Data;

public class EfSubscriptionClaimStore : ISubscriptionClaimStore
{
    private const string PrimaryKeyName = "PK_SubscriptionClaims";

    private readonly CatalogContext _dbContext;

    public EfSubscriptionClaimStore(CatalogContext dbContext)
    {
        _dbContext = dbContext;
    }

    public async Task<bool> TryAddAsync(SubscriptionClaim claim, CancellationToken cancellationToken = default)
    {
        // Only spares the database (and its error log) an insert that is bound to fail. Two requests
        // can both pass this check; the primary key below is what refuses the second one.
        if (await FindAsync(claim.Key, cancellationToken) is not null) return false;

        try
        {
            _dbContext.SubscriptionClaims.Add(claim);
            await _dbContext.SaveChangesAsync(cancellationToken);
            return true;
        }
        // Judged from the exception alone: the winner may already have released its claim, so
        // looking the row up again would not tell a duplicate from a real failure.
        catch (ArgumentException)
        {
            return false; // the in-memory provider's duplicate key
        }
        // A relational database names the violated constraint, whatever language its message is in.
        catch (DbUpdateException ex) when (ex.InnerException?.Message.Contains(PrimaryKeyName) == true)
        {
            return false;
        }
        finally
        {
            Detach(claim);
        }
    }

    public Task<SubscriptionClaim?> FindAsync(string key, CancellationToken cancellationToken = default) =>
        _dbContext.SubscriptionClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, cancellationToken);

    public async Task<bool> TryUpdateAsync(SubscriptionClaim claim, CancellationToken cancellationToken = default)
    {
        // Attaching remembers the current version as the one the row must still have.
        var entry = _dbContext.SubscriptionClaims.Attach(claim);
        claim.RenewVersion();
        entry.State = EntityState.Modified;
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
            Detach(claim);
        }
    }

    public async Task ReleaseAsync(SubscriptionClaim claim, CancellationToken cancellationToken = default)
    {
        _dbContext.SubscriptionClaims.Remove(claim);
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
            Detach(claim);
        }
    }

    private void Detach(SubscriptionClaim claim) => _dbContext.Entry(claim).State = EntityState.Detached;
}

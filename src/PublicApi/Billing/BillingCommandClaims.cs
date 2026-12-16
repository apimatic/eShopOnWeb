using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public interface IBillingCommandClaims
{
    Task<bool> TryClaimAsync(
        string key,
        string operation,
        string caller,
        string target,
        string idempotencyKey,
        CancellationToken cancellationToken);

    Task ReleaseAsync(string key, CancellationToken cancellationToken);
}

public class BillingCommandClaims : IBillingCommandClaims
{
    private readonly CatalogContext _dbContext;

    public BillingCommandClaims(CatalogContext dbContext)
    {
        _dbContext = dbContext;
    }

    public async Task<bool> TryClaimAsync(
        string key,
        string operation,
        string caller,
        string target,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        if (await _dbContext.BillingCommandClaims
                .AsNoTracking()
                .AnyAsync(claim => claim.Key == key, cancellationToken))
        {
            return false;
        }

        var claim = new BillingCommandClaim
        {
            Key = key,
            Operation = operation,
            Caller = caller,
            Target = target,
            IdempotencyKey = idempotencyKey,
        };

        _dbContext.BillingCommandClaims.Add(claim);

        try
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException)
        {
            _dbContext.Entry(claim).State = EntityState.Detached;
            return false;
        }
        catch (InvalidOperationException)
        {
            _dbContext.Entry(claim).State = EntityState.Detached;
            return false;
        }
    }

    public async Task ReleaseAsync(string key, CancellationToken cancellationToken)
    {
        try
        {
            var claim = await _dbContext.BillingCommandClaims
                .FirstOrDefaultAsync(item => item.Key == key, cancellationToken);

            if (claim is null)
            {
                return;
            }

            _dbContext.BillingCommandClaims.Remove(claim);
            await _dbContext.SaveChangesAsync(cancellationToken);
        }
        catch
        {
            // A failed release leaves a stale claim, which is safer than reporting a write as failed twice.
        }
    }
}

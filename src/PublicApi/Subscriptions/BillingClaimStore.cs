using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Stores insert-or-fail claims in the application's own CatalogContext. A primary-key
/// conflict on AddAsync is the refusal that stops a second caller before it reaches Maxio.
/// </summary>
public sealed class BillingClaimStore(IRepository<BillingClaim> claims)
{
    public Task<BillingClaim?> GetAsync(string key, CancellationToken cancellationToken) =>
        claims.GetByIdAsync(key, cancellationToken);

    public async Task<bool> TryAcquireAsync(BillingClaim claim, CancellationToken cancellationToken)
    {
        try
        {
            await claims.AddAsync(claim, cancellationToken);
            return true;
        }
        catch (DbUpdateException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            // The InMemory provider reports a duplicate key this way.
            return false;
        }
    }

    public Task SaveAsync(BillingClaim claim, CancellationToken cancellationToken) =>
        claims.UpdateAsync(claim, cancellationToken);

    public Task ReleaseAsync(BillingClaim claim, CancellationToken cancellationToken) =>
        claims.DeleteAsync(claim, cancellationToken);

    /// <summary>
    /// Waits briefly for the winning claimant to record an outcome. A read-before-write is not a
    /// guard; this is only how a rejected second caller learns the first caller's result.
    /// </summary>
    public async Task<BillingClaim> WaitForCompletionAsync(string key, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var claim = await GetAsync(key, cancellationToken);
            if (claim is null) throw new BillingConflictException(
                "Another enrollment is already in progress for this account. Please retry shortly.");
            if (claim.State != BillingClaim.StatePending) return claim;
            await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
        }

        return await GetAsync(key, cancellationToken) ?? throw new BillingConflictException(
            "Another enrollment is already in progress for this account. Please retry shortly.");
    }
}

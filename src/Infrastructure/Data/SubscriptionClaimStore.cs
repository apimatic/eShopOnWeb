using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>
/// Claim storage on <see cref="CatalogContext"/>. Each call uses its own context, so that a refused insert
/// leaves nothing tracked and every claim is committed before the billing provider is called.
/// </summary>
public class SubscriptionClaimStore : ISubscriptionClaimStore
{
    private readonly IServiceScopeFactory _scopes;

    public SubscriptionClaimStore(IServiceScopeFactory scopes)
    {
        _scopes = scopes;
    }

    public Task<bool> TryAddAsync(BillingCustomerClaim claim, CancellationToken cancellationToken) =>
        TryInsertAsync(claim,
            async () => await FindCustomerClaimAsync(claim.CustomerReference, cancellationToken) is not null,
            cancellationToken);

    public Task<bool> TryAddAsync(SubscriptionClaim claim, CancellationToken cancellationToken) =>
        TryInsertAsync(claim,
            async () => await FindSubscriptionClaimAsync(claim.CustomerReference, claim.PlanHandle, cancellationToken) is not null,
            cancellationToken);

    public async Task<BillingCustomerClaim?> FindCustomerClaimAsync(string customerReference,
        CancellationToken cancellationToken)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        return await context.BillingCustomerClaims.AsNoTracking()
            .FirstOrDefaultAsync(c => c.CustomerReference == customerReference, cancellationToken);
    }

    public async Task<SubscriptionClaim?> FindSubscriptionClaimAsync(string customerReference, string planHandle,
        CancellationToken cancellationToken)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        return await context.SubscriptionClaims.AsNoTracking()
            .FirstOrDefaultAsync(c => c.CustomerReference == customerReference && c.PlanHandle == planHandle,
                cancellationToken);
    }

    public Task UpdateAsync(BillingCustomerClaim claim) => SaveAsync(context => context.Update(claim));

    public Task UpdateAsync(SubscriptionClaim claim) => SaveAsync(context => context.Update(claim));

    public Task ReleaseAsync(BillingCustomerClaim claim) => SaveAsync(context => context.Remove(claim));

    public Task ReleaseAsync(SubscriptionClaim claim) => SaveAsync(context => context.Remove(claim));

    private async Task<bool> TryInsertAsync(object claim, Func<Task<bool>> isHeld,
        CancellationToken cancellationToken)
    {
        // Only spares the log an expected failure on repeat requests. The insert below is the guard.
        if (await isHeld())
        {
            return false;
        }

        try
        {
            await using var scope = _scopes.CreateAsyncScope();
            var context = scope.ServiceProvider.GetRequiredService<CatalogContext>();
            context.Add(claim);
            await context.SaveChangesAsync(cancellationToken);
            return true;
        }
        // A duplicate key is a DbUpdateException on a relational database and an ArgumentException on the
        // in-memory provider. Anything else that fails the save is rethrown.
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
        {
            if (await isHeld())
            {
                return false;
            }

            throw;
        }
    }

    private async Task SaveAsync(Action<CatalogContext> change)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        change(context);
        try
        {
            await context.SaveChangesAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            // The claim was released or replaced by another request; theirs stands.
        }
    }
}

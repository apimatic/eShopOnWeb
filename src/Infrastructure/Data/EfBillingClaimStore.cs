using System;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>
/// Stores billing claims in <see cref="CatalogContext"/>. Each operation uses its own context, so a
/// refused insert does not leave a failed entity tracked for later saves.
/// </summary>
public class EfBillingClaimStore : IBillingClaimStore
{
    private readonly IServiceScopeFactory _scopeFactory;

    public EfBillingClaimStore(IServiceScopeFactory scopeFactory)
    {
        _scopeFactory = scopeFactory;
    }

    public async Task<bool> TryAcquireAsync(BillingClaim claim)
    {
        // Only keeps the ordinary repeat request out of the error log. It guards nothing: two callers
        // can both get past it, and the primary key below is what refuses the second.
        if (await GetAsync(claim.Key) is not null)
        {
            return false;
        }

        await using var scope = _scopeFactory.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        context.Set<BillingClaim>().Add(claim);

        try
        {
            await context.SaveChangesAsync();
            return true;
        }
        // SQL Server reports a duplicate key as DbUpdateException; the in-memory provider as ArgumentException.
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
        {
            if (await GetAsync(claim.Key) is not null)
            {
                return false;
            }

            throw;
        }
    }

    public async Task<BillingClaim?> GetAsync(string key)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        return await context.Set<BillingClaim>().AsNoTracking().FirstOrDefaultAsync(c => c.Key == key);
    }

    public Task CompleteAsync(string key, string attemptReference, int? subscriptionId) =>
        ChangeAsync(key, attemptReference, (_, claim) => claim.Complete(subscriptionId));

    public Task ReleaseAsync(string key, string attemptReference) =>
        ChangeAsync(key, attemptReference, (context, claim) => context.Remove(claim));

    private async Task ChangeAsync(string key, string attemptReference, Action<CatalogContext, BillingClaim> change)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<CatalogContext>();

        var claim = await context.Set<BillingClaim>().FirstOrDefaultAsync(c => c.Key == key);
        if (claim is null || claim.AttemptReference != attemptReference)
        {
            return;
        }

        change(context, claim);

        try
        {
            await context.SaveChangesAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            // Another request changed or released this claim first; its change stands.
        }
    }
}

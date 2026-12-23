using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>
/// Keeps <see cref="BillingClaim"/> rows in <see cref="CatalogContext"/>. Every operation uses its own
/// context so a refused insert never leaves a tracked entity behind in the request's context.
/// </summary>
public class BillingClaimStore : IBillingClaimStore
{
    private readonly IServiceScopeFactory _scopeFactory;

    public BillingClaimStore(IServiceScopeFactory scopeFactory)
    {
        _scopeFactory = scopeFactory;
    }

    public async Task<bool> TryAddAsync(BillingClaim claim, CancellationToken cancellationToken = default)
    {
        const int Attempts = 3;

        for (var attempt = 1; ; attempt++)
        {
            using var scope = _scopeFactory.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<CatalogContext>();
            context.Set<BillingClaim>().Add(claim);

            try
            {
                await context.SaveChangesAsync(cancellationToken);
                return true;
            }
            // The in-memory provider reports a duplicate key as the underlying dictionary's ArgumentException.
            catch (ArgumentException) when (context.Database.IsInMemory())
            {
                return false;
            }
            catch (DbUpdateException)
            {
                if (await FindAsync(claim.Key, cancellationToken) is not null)
                {
                    return false;
                }

                // Either the holder released the row just now, or the insert itself is failing.
                if (attempt == Attempts)
                {
                    throw;
                }
            }
        }
    }

    public async Task<BillingClaim?> FindAsync(string key, CancellationToken cancellationToken = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<CatalogContext>();

        return await context.Set<BillingClaim>()
            .AsNoTracking()
            .FirstOrDefaultAsync(claim => claim.Key == key, cancellationToken);
    }

    public Task MarkOutcomeUnknownAsync(string key, string token, CancellationToken cancellationToken = default)
        => ChangeAsync(key, token, (_, claim) => claim.MarkOutcomeUnknown(), cancellationToken);

    public Task ReleaseAsync(string key, string token, CancellationToken cancellationToken = default)
        => ChangeAsync(key, token, (context, claim) => context.Set<BillingClaim>().Remove(claim), cancellationToken);

    private async Task ChangeAsync(string key, string token, Action<CatalogContext, BillingClaim> change,
        CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<CatalogContext>();

        var claim = await context.Set<BillingClaim>().FirstOrDefaultAsync(c => c.Key == key, cancellationToken);
        if (claim is null || claim.Token != token)
        {
            return;
        }

        change(context, claim);

        try
        {
            await context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Another request replaced or removed the claim in between; it is theirs now.
        }
    }
}

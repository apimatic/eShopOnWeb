using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Keeps claims in <see cref="CatalogContext"/>. Every call uses a context of its own: a refused insert would
/// otherwise stay tracked and make every later save on the request's context fail again.
/// </summary>
public class BillingClaimStore : IBillingClaimStore
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<BillingClaimStore> _logger;

    public BillingClaimStore(IServiceScopeFactory scopeFactory, TimeProvider timeProvider, ILogger<BillingClaimStore> logger)
    {
        _scopeFactory = scopeFactory;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task<BillingClaim?> TryClaimAsync(string id)
    {
        var claim = new BillingClaim(id, _timeProvider.GetUtcNow());
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var context = scope.ServiceProvider.GetRequiredService<CatalogContext>();
            context.Add(claim);
            await context.SaveChangesAsync();
            return claim;
        }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
        {
            // A duplicate key: DbUpdateException from SQL Server, ArgumentException from the in-memory provider.
            // Anything else that failed the insert left no row behind and is a real error.
            if (await FindAsync(id, CancellationToken.None) is null)
            {
                _logger.LogWarning(ex, "Inserting billing claim {ClaimId} failed and no such claim exists.", id);
                throw;
            }

            return null;
        }
    }

    public async Task<BillingClaim?> FindAsync(string id, CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        return await context.Set<BillingClaim>().AsNoTracking().SingleOrDefaultAsync(c => c.Id == id, cancellationToken);
    }

    public async Task<BillingClaim?> TryTakeOverAsync(BillingClaim claim) =>
        await TryChangeAsync(claim, (_, c) => c.TakeOver(_timeProvider.GetUtcNow())) ? claim : null;

    public Task CompleteAsync(BillingClaim claim, string providerId) =>
        TryChangeAsync(claim, (_, c) => c.Complete(providerId));

    public Task MarkOutcomeUnknownAsync(BillingClaim claim) =>
        TryChangeAsync(claim, (_, c) => c.MarkOutcomeUnknown());

    public Task ReleaseAsync(BillingClaim claim) =>
        TryChangeAsync(claim, (context, c) => context.Remove(c));

    private async Task<bool> TryChangeAsync(BillingClaim claim, Action<CatalogContext, BillingClaim> change)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        context.Attach(claim);
        change(context, claim);
        try
        {
            await context.SaveChangesAsync();
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            _logger.LogWarning("Billing claim {ClaimId} has changed hands; leaving it alone.", claim.Id);
            return false;
        }
    }
}

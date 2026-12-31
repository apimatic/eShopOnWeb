using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>
/// Keeps billing claims in <see cref="CatalogContext"/>. Every operation uses its own context so that a
/// refused insert never leaves a tracked entity behind in the caller's unit of work.
/// </summary>
public class BillingClaimStore : IBillingClaimStore
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TimeProvider _timeProvider;

    public BillingClaimStore(IServiceScopeFactory scopeFactory, TimeProvider timeProvider)
    {
        _scopeFactory = scopeFactory;
        _timeProvider = timeProvider;
    }

    public async Task<bool> TryClaimAsync(BillingClaim claim, CancellationToken cancellationToken = default)
    {
        // Only spares the error log EF writes for a refused insert. Two callers can both get past this;
        // the primary key below is what lets just one of them win.
        if (await FindAsync(claim.Key, cancellationToken) is not null)
        {
            return false;
        }

        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var context = scope.ServiceProvider.GetRequiredService<CatalogContext>();
            context.BillingClaims.Add(claim);
            await context.SaveChangesAsync(cancellationToken);
            return true;
        }
        // SQL Server reports a primary key violation as DbUpdateException; the in-memory provider may
        // surface the underlying ArgumentException instead.
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
        {
            if (await FindAsync(claim.Key, cancellationToken) is null)
            {
                throw;
            }

            return false;
        }
    }

    public async Task<BillingClaim?> FindAsync(string key, CancellationToken cancellationToken = default)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        return await context.BillingClaims.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Key == key, cancellationToken);
    }

    public Task CompleteAsync(string key, Guid token, int providerId, CancellationToken cancellationToken = default) =>
        ChangeAsync(key, token, (_, claim) => claim.Complete(providerId, _timeProvider.GetUtcNow()), cancellationToken);

    public Task MarkUnknownAsync(string key, Guid token, CancellationToken cancellationToken = default) =>
        ChangeAsync(key, token, (_, claim) => claim.MarkUnknown(_timeProvider.GetUtcNow()), cancellationToken);

    public Task ReleaseAsync(string key, Guid token, CancellationToken cancellationToken = default) =>
        ChangeAsync(key, token, (context, claim) => context.BillingClaims.Remove(claim), cancellationToken);

    private async Task ChangeAsync(string key, Guid token, Action<CatalogContext, BillingClaim> change,
        CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var claim = await context.BillingClaims.FirstOrDefaultAsync(c => c.Key == key, cancellationToken);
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
            // Someone else released or replaced this claim first; their change stands.
        }
    }
}

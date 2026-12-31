using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>
/// Keeps subscription claims in <see cref="CatalogContext"/>. Every operation uses its own context so that
/// a refused insert leaves nothing tracked behind.
/// </summary>
public class SubscriptionClaimStore : ISubscriptionClaimStore
{
    private readonly IServiceScopeFactory _scopeFactory;

    public SubscriptionClaimStore(IServiceScopeFactory scopeFactory)
    {
        _scopeFactory = scopeFactory;
    }

    public async Task<ClaimAttempt> TryAcquireAsync(SubscriptionClaim claim, CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<CatalogContext>();

        var held = await FindAsync(context, claim.CustomerReference, cancellationToken);
        if (held is null)
        {
            context.Add(claim);
            try
            {
                await context.SaveChangesAsync(cancellationToken);
                return new ClaimAttempt(true, claim);
            }
            // The primary key refused a second claim. SQL Server reports that as DbUpdateException,
            // the in-memory provider as ArgumentException.
            catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
            {
                var winner = await ReadAsync(claim.CustomerReference, cancellationToken);
                if (winner is null)
                {
                    throw;
                }

                return new ClaimAttempt(false, winner);
            }
        }

        if (!held.CanBeTakenOver(DateTimeOffset.UtcNow))
        {
            return new ClaimAttempt(false, held);
        }

        held.TakeOver(claim);
        try
        {
            await context.SaveChangesAsync(cancellationToken);
            return new ClaimAttempt(true, held);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Somebody else took over (or released) it first.
            return new ClaimAttempt(false, await ReadAsync(claim.CustomerReference, cancellationToken) ?? claim);
        }
    }

    public async Task UpdateAsync(SubscriptionClaim claim, CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<CatalogContext>();

        context.Update(claim);
        try
        {
            await context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // The claim is no longer ours to change.
        }
    }

    public async Task ReleaseAsync(SubscriptionClaim claim, CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<CatalogContext>();

        context.Remove(claim);
        try
        {
            await context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Already gone, or taken over after it expired: leave the new holder's claim alone.
        }
    }

    private async Task<SubscriptionClaim?> ReadAsync(string customerReference, CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<CatalogContext>();

        return await FindAsync(context, customerReference, cancellationToken);
    }

    private static Task<SubscriptionClaim?> FindAsync(CatalogContext context, string customerReference,
        CancellationToken cancellationToken) =>
        context.SubscriptionClaims.FirstOrDefaultAsync(c => c.CustomerReference == customerReference, cancellationToken);
}

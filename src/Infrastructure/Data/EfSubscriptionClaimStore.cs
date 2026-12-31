using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>
/// Claims kept in <see cref="CatalogContext"/>. The primary key rejects a second claim. Each
/// operation uses its own context so that a rejected insert leaves nothing tracked behind.
/// </summary>
public class EfSubscriptionClaimStore : ISubscriptionClaimStore
{
    private const int MaxAttempts = 3;

    private readonly IServiceScopeFactory _scopeFactory;

    public EfSubscriptionClaimStore(IServiceScopeFactory scopeFactory)
    {
        _scopeFactory = scopeFactory;
    }

    public async Task<ClaimAttempt> TryAcquireAsync(string key, TimeSpan lease, CancellationToken cancellationToken)
    {
        var ownerToken = Guid.NewGuid();
        Exception? rejection = null;

        // A claim can be released between a rejected insert and reading it back, hence the retries.
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var context = scope.ServiceProvider.GetRequiredService<CatalogContext>();
            var claim = await context.SubscriptionClaims.SingleOrDefaultAsync(c => c.Key == key, cancellationToken);

            if (claim is null)
            {
                context.SubscriptionClaims.Add(new SubscriptionClaim(key, ownerToken, DateTimeOffset.UtcNow));
                try
                {
                    await context.SaveChangesAsync(cancellationToken);
                    return new ClaimAttempt(true, ownerToken, SubscriptionClaimStatus.Pending);
                }
                // The primary key rejected a second claim. SQL Server reports that as DbUpdateException,
                // the in-memory provider as ArgumentException.
                catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
                {
                    rejection = ex;
                    continue;
                }
            }

            var status = claim.Status;
            var now = DateTimeOffset.UtcNow;
            if (now - claim.UpdatedAt < lease)
            {
                return new ClaimAttempt(false, Guid.Empty, status);
            }

            claim.TakeOver(ownerToken, now);
            try
            {
                await context.SaveChangesAsync(cancellationToken);
                return new ClaimAttempt(true, ownerToken, SubscriptionClaimStatus.Pending);
            }
            catch (DbUpdateConcurrencyException)
            {
                // Another caller took it over, or released it, first.
                return new ClaimAttempt(false, Guid.Empty, SubscriptionClaimStatus.Pending);
            }
        }

        // Still being claimed and released by others, or the store is refusing the insert outright.
        throw new InvalidOperationException("The billing claim could not be stored.", rejection);
    }

    public async Task MarkUnknownAsync(string key, Guid ownerToken, CancellationToken cancellationToken)
    {
        await ChangeOwnedAsync(key, ownerToken,
            (_, claim) => claim.MarkUnknown(DateTimeOffset.UtcNow), cancellationToken);
    }

    public async Task ReleaseAsync(string key, Guid ownerToken, CancellationToken cancellationToken)
    {
        await ChangeOwnedAsync(key, ownerToken,
            (context, claim) => context.SubscriptionClaims.Remove(claim), cancellationToken);
    }

    private async Task ChangeOwnedAsync(string key, Guid ownerToken,
        Action<CatalogContext, SubscriptionClaim> change, CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var claim = await context.SubscriptionClaims.SingleOrDefaultAsync(c => c.Key == key, cancellationToken);
        if (claim is null || claim.OwnerToken != ownerToken)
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
            // The claim changed hands meanwhile; its new owner decides what happens to it.
        }
    }
}

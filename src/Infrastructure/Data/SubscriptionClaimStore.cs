using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>
/// Claim storage on its own <see cref="CatalogContext"/>, so claim writes are independent of anything else the
/// request tracks. The context that acquired a claim keeps tracking it, which lets EF apply the concurrency
/// token on every later save. Register as scoped or transient: one instance holds at most one claim.
/// </summary>
public sealed class SubscriptionClaimStore : ISubscriptionClaimStore, IAsyncDisposable
{
    private readonly DbContextOptions<CatalogContext> _options;
    private readonly TimeProvider _timeProvider;
    private CatalogContext? _holder;

    public SubscriptionClaimStore(DbContextOptions<CatalogContext> options, TimeProvider timeProvider)
    {
        _options = options;
        _timeProvider = timeProvider;
    }

    public async Task<SubscriptionClaim?> TryAcquireAsync(string userReference, CancellationToken cancellationToken = default)
    {
        var context = new CatalogContext(_options);
        var held = false;
        try
        {
            // The read only picks between insert and take-over. Neither can succeed twice: the primary key
            // refuses a second insert, and the concurrency token a second take-over.
            var claim = await context.SubscriptionClaims
                .SingleOrDefaultAsync(c => c.UserReference == userReference, cancellationToken);
            var now = _timeProvider.GetUtcNow();

            if (claim is null)
            {
                claim = new SubscriptionClaim(userReference, now);
                context.SubscriptionClaims.Add(claim);
            }
            else if (claim.IsAvailable(now))
            {
                claim.Take(now);
            }
            else
            {
                return null;
            }

            var isInsert = context.Entry(claim).State == EntityState.Added;
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateConcurrencyException)
            {
                return null; // Another request took it over between our read and our write.
            }
            catch (Exception ex) when (isInsert && ex is DbUpdateException or ArgumentException)
            {
                // A duplicate key is DbUpdateException on SQL Server, ArgumentException on the in-memory provider.
                if (await ExistsAsync(userReference, cancellationToken))
                {
                    return null;
                }

                throw;
            }

            await DisposeAsync();
            _holder = context;
            held = true;
            return claim;
        }
        finally
        {
            if (!held)
            {
                await context.DisposeAsync();
            }
        }
    }

    public async Task SaveAsync(SubscriptionClaim claim, CancellationToken cancellationToken = default)
    {
        if (_holder is null || _holder.Entry(claim).State == EntityState.Detached)
        {
            throw new InvalidOperationException("This subscription claim is not held by this store.");
        }

        await _holder.SaveChangesAsync(cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (_holder is not null)
        {
            await _holder.DisposeAsync();
            _holder = null;
        }
    }

    private async Task<bool> ExistsAsync(string userReference, CancellationToken cancellationToken)
    {
        await using var context = new CatalogContext(_options);
        return await context.SubscriptionClaims.AnyAsync(c => c.UserReference == userReference, cancellationToken);
    }
}

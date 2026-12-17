using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.Infrastructure.Data;

public class SubscriptionClaimStore : ISubscriptionClaimStore
{
    private readonly IServiceScopeFactory _scopeFactory;

    public SubscriptionClaimStore(IServiceScopeFactory scopeFactory)
    {
        _scopeFactory = scopeFactory;
    }

    public async Task<ClaimAttempt> TryClaimAsync(
        string claimKey,
        string userId,
        string kind,
        string reference,
        string? productHandle,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var claim = new SubscriptionClaim
        {
            ClaimKey = claimKey,
            UserId = userId,
            Kind = kind,
            State = SubscriptionClaimStates.Pending,
            Reference = reference,
            ProductHandle = productHandle,
            CreatedAt = now,
            UpdatedAt = now
        };

        using (var scope = _scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
            db.SubscriptionClaims.Add(claim);
            try
            {
                await db.SaveChangesAsync(cancellationToken);
                return new ClaimAttempt(true, null);
            }
            catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
            {
                var existing = await GetAsync(claimKey, cancellationToken);
                if (existing is null)
                {
                    throw;
                }

                return new ClaimAttempt(false, existing);
            }
        }
    }

    public async Task<SubscriptionClaim?> GetAsync(string claimKey, CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        return await db.SubscriptionClaims
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.ClaimKey == claimKey, cancellationToken);
    }

    public async Task CompleteAsync(
        string claimKey,
        int? maxioCustomerId,
        int? maxioSubscriptionId,
        CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var claim = await db.SubscriptionClaims.FirstOrDefaultAsync(c => c.ClaimKey == claimKey, cancellationToken);
        if (claim is null)
        {
            return;
        }

        claim.State = SubscriptionClaimStates.Completed;
        if (maxioCustomerId.HasValue)
        {
            claim.MaxioCustomerId = maxioCustomerId.Value;
        }

        if (maxioSubscriptionId.HasValue)
        {
            claim.MaxioSubscriptionId = maxioSubscriptionId.Value;
        }

        claim.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task MarkUnknownAsync(string claimKey, CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var claim = await db.SubscriptionClaims.FirstOrDefaultAsync(c => c.ClaimKey == claimKey, cancellationToken);
        if (claim is null)
        {
            return;
        }

        claim.State = SubscriptionClaimStates.Unknown;
        claim.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task ReleaseAsync(string claimKey, CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var claim = await db.SubscriptionClaims.FirstOrDefaultAsync(c => c.ClaimKey == claimKey, cancellationToken);
        if (claim is null)
        {
            return;
        }

        db.SubscriptionClaims.Remove(claim);
        await db.SaveChangesAsync(cancellationToken);
    }
}

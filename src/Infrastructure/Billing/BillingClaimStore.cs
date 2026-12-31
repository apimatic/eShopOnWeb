using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Keeps <see cref="BillingClaim"/> rows in the application's own database. Each operation uses a
/// context of its own: a refused insert would otherwise stay tracked and fail the next save.
/// </summary>
internal sealed class BillingClaimStore
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IOptions<MaxioSettings> _settings;
    private readonly TimeProvider _clock;

    public BillingClaimStore(IServiceScopeFactory scopeFactory, IOptions<MaxioSettings> settings, TimeProvider clock)
    {
        _scopeFactory = scopeFactory;
        _settings = settings;
        _clock = clock;
    }

    /// <summary>Inserts the claim, or returns null when someone else holds it.</summary>
    public async Task<BillingClaim?> TryClaimAsync(string kind, string reference, CancellationToken cancellationToken)
    {
        const int maxAttempts = 3;
        var claim = new BillingClaim(KeyOf(kind, reference), kind, reference, _clock.GetUtcNow());

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var scope = _scopeFactory.CreateAsyncScope();
                var context = ContextOf(scope);
                context.BillingClaims.Add(claim);
                await context.SaveChangesAsync(cancellationToken);
                return claim;
            }
            // SQL Server reports a duplicate key as DbUpdateException, the in-memory store as ArgumentException.
            catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
            {
                if (await FindAsync(kind, reference, cancellationToken) is not null)
                {
                    return null;
                }

                // Nobody holds it: either it has just been released, or this is not about a duplicate at all.
                if (attempt == maxAttempts)
                {
                    throw;
                }
            }
        }
    }

    public async Task<BillingClaim?> FindAsync(string kind, string reference, CancellationToken cancellationToken)
    {
        var key = KeyOf(kind, reference);
        await using var scope = _scopeFactory.CreateAsyncScope();
        return await ContextOf(scope).BillingClaims.AsNoTracking()
            .SingleOrDefaultAsync(c => c.Id == key, cancellationToken);
    }

    /// <summary>Claims that are not completed and were made before the given moment, oldest first.</summary>
    public async Task<IReadOnlyList<BillingClaim>> ListOpenAsync(DateTimeOffset claimedBefore, int max, CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        return await ContextOf(scope).BillingClaims.AsNoTracking()
            .Where(c => c.Status != BillingClaimStatus.Completed && c.ClaimedAt < claimedBefore)
            .OrderBy(c => c.ClaimedAt)
            .Take(max)
            .ToListAsync(cancellationToken);
    }

    /// <summary>True when the claim belongs to the Maxio site this application is configured for.</summary>
    public bool IsForConfiguredSite(BillingClaim claim) => claim.Id == KeyOf(claim.Kind, claim.Reference);

    public Task<bool> TryCompleteAsync(BillingClaim claim, int providerId) =>
        TryChangeAsync(claim, (_, c) => c.Complete(providerId));

    public Task<bool> TryMarkUnknownAsync(BillingClaim claim) =>
        TryChangeAsync(claim, (_, c) => c.MarkUnknown());

    public Task<bool> TryReleaseAsync(BillingClaim claim) =>
        TryChangeAsync(claim, (context, c) => context.BillingClaims.Remove(c));

    /// <summary>
    /// Returns false when someone else changed the claim first. Not cancellable: it records something
    /// that has already happened.
    /// </summary>
    private async Task<bool> TryChangeAsync(BillingClaim claim, Action<CatalogContext, BillingClaim> change)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var context = ContextOf(scope);
        context.BillingClaims.Attach(claim);
        change(context, claim);

        try
        {
            await context.SaveChangesAsync(CancellationToken.None);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            return false;
        }
    }

    private string KeyOf(string kind, string reference) =>
        BillingReferences.ClaimKey(_settings.Value, kind, reference);

    private static CatalogContext ContextOf(AsyncServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<CatalogContext>();
}

using System;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>
/// Keeps billing claims in the catalog database. Every operation uses its own context, because a
/// refused insert would otherwise stay tracked and fail every later save of the request.
/// </summary>
public class BillingClaimStore : IBillingClaimStore
{
    private const int MaxAcquireAttempts = 3;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TimeProvider _timeProvider;

    public BillingClaimStore(IServiceScopeFactory scopeFactory, TimeProvider timeProvider)
    {
        _scopeFactory = scopeFactory;
        _timeProvider = timeProvider;
    }

    public async Task<(BillingClaim Claim, bool Acquired)> TryAcquireAsync(string reference)
    {
        for (var attempt = 1; ; attempt++)
        {
            // Spares the usual duplicate a failed insert, which EF logs as an error. The insert is still what decides.
            var existing = await FindAsync(reference);
            if (existing != null)
            {
                return (existing, false);
            }

            try
            {
                var claim = new BillingClaim(reference, _timeProvider.GetUtcNow());
                await WithContextAsync(async context =>
                {
                    context.BillingClaims.Add(claim);
                    await context.SaveChangesAsync();
                });
                return (claim, true);
            }
            // SQL Server reports the taken primary key as DbUpdateException, the in-memory provider as ArgumentException.
            // The next round finds the claim that won. Without one, the insert failed for another reason.
            catch (Exception ex) when ((ex is DbUpdateException or ArgumentException) && attempt < MaxAcquireAttempts)
            {
            }
        }
    }

    public async Task<BillingClaim?> TryTakeOverAsync(BillingClaim staleClaim)
    {
        BillingClaim? taken = null;
        await UpdateIfHeldAsync(staleClaim, (_, claim) =>
        {
            claim.TakeOver(_timeProvider.GetUtcNow());
            taken = claim;
        }, onLost: () => taken = null);
        return taken;
    }

    public Task CompleteAsync(BillingClaim claim, string providerId) =>
        UpdateIfHeldAsync(claim, (_, stored) => stored.Complete(providerId));

    public Task MarkOutcomeUnknownAsync(BillingClaim claim) =>
        UpdateIfHeldAsync(claim, (_, stored) => stored.MarkOutcomeUnknown());

    public Task ReleaseAsync(BillingClaim claim) =>
        UpdateIfHeldAsync(claim, (context, stored) => context.BillingClaims.Remove(stored));

    private async Task<BillingClaim?> FindAsync(string reference)
    {
        BillingClaim? claim = null;
        await WithContextAsync(async context =>
            claim = await context.BillingClaims.AsNoTracking().SingleOrDefaultAsync(c => c.Reference == reference));
        return claim;
    }

    /// <summary>Applies a change only while the claim still belongs to the attempt the caller knows about.</summary>
    private Task UpdateIfHeldAsync(BillingClaim claim, Action<CatalogContext, BillingClaim> change, Action? onLost = null) =>
        WithContextAsync(async context =>
        {
            var stored = await context.BillingClaims.SingleOrDefaultAsync(c => c.Reference == claim.Reference);
            if (stored == null || stored.AttemptToken != claim.AttemptToken)
            {
                return;
            }

            change(context, stored);
            try
            {
                await context.SaveChangesAsync();
            }
            catch (DbUpdateConcurrencyException)
            {
                // Another request took the claim over between the read and the save.
                onLost?.Invoke();
            }
        });

    private async Task WithContextAsync(Func<CatalogContext, Task> action)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        await action(scope.ServiceProvider.GetRequiredService<CatalogContext>());
    }
}

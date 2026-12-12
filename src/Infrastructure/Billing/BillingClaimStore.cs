using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>Proof that the caller holds a claim, and what the claim looked like before it was taken.</summary>
public sealed record BillingClaimHandle(
    string Key,
    Guid Version,
    bool IsNew,
    BillingClaimState? PreviousState,
    int? PreviousProviderId);

/// <summary>Thrown when another request currently holds the claim (a live Pending claim).</summary>
public sealed class BillingClaimBusyException : Exception
{
    public BillingClaimBusyException(string key) : base($"Billing claim '{key}' is held by another request.") => Key = key;
    public string Key { get; }
}

/// <summary>
/// Duplicate-prevention claims kept in <see cref="CatalogContext"/>, the store this codebase already uses.
/// Order of use for every billing write: claim → SDK call → record the result.
/// <list type="bullet">
/// <item>A new claim is an INSERT keyed by the write's reference: the store's primary key refuses a second one.</item>
/// <item>An existing Completed / Unknown / stale Pending claim is taken over by an UPDATE guarded by the
/// <see cref="BillingClaim.Version"/> concurrency token, so only one of several racing callers wins.</item>
/// </list>
/// Every operation runs on its own short-lived <see cref="CatalogContext"/> so a refused insert never leaves
/// state tracked in the request's context.
/// </summary>
public class BillingClaimStore
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TimeProvider _clock;
    private readonly ILogger<BillingClaimStore> _logger;

    public BillingClaimStore(IServiceScopeFactory scopeFactory, TimeProvider clock, ILogger<BillingClaimStore> logger)
    {
        _scopeFactory = scopeFactory;
        _clock = clock;
        _logger = logger;
    }

    /// <summary>
    /// Takes the claim for <paramref name="key"/>, or throws <see cref="BillingClaimBusyException"/> when a live
    /// Pending claim (updated less than <paramref name="staleAfter"/> ago) is held by someone else.
    /// </summary>
    public async Task<BillingClaimHandle> AcquireAsync(string key, TimeSpan staleAfter, CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();

        // The read only avoids a needless refused insert (and EF's error log for it) in the common
        // "claim already exists" case. It is NOT the guard: when it finds nothing, the INSERT below is, and the
        // store's primary key refuses the second of two racing callers.
        var existing = await db.BillingClaims.SingleOrDefaultAsync(c => c.Key == key, cancellationToken);
        if (existing is null)
        {
            var fresh = new BillingClaim(key, _clock.GetUtcNow());
            if (await TryInsertAsync(fresh, cancellationToken))
            {
                return new BillingClaimHandle(key, fresh.Version, IsNew: true, PreviousState: null, PreviousProviderId: null);
            }

            // Lost the insert race: someone else holds a fresh Pending claim.
            throw new BillingClaimBusyException(key);
        }

        // A claim exists. Take it over only when nobody is actively working on it.

        var now = _clock.GetUtcNow();
        if (existing.State == BillingClaimState.Pending && now - existing.UpdatedAt < staleAfter)
        {
            throw new BillingClaimBusyException(key);
        }

        var previousState = existing.State;
        var previousProviderId = existing.ProviderId;
        if (previousState == BillingClaimState.Pending)
        {
            _logger.LogWarning("Taking over stale billing claim {ClaimKey} last updated {UpdatedAt}", key, existing.UpdatedAt);
        }

        existing.MarkPending(now);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new BillingClaimBusyException(key);
        }

        return new BillingClaimHandle(key, existing.Version, IsNew: false, previousState, previousProviderId);
    }

    public Task CompleteAsync(BillingClaimHandle handle, int providerId) =>
        UpdateAsync(handle, claim => claim.MarkCompleted(providerId, _clock.GetUtcNow()));

    public Task MarkUnknownAsync(BillingClaimHandle handle) =>
        UpdateAsync(handle, claim => claim.MarkUnknown(_clock.GetUtcNow()));

    /// <summary>
    /// Gives the claim up. When the provider definitively refused the write, or the claim is new, the row is
    /// deleted so a later request can try again; otherwise the claim's previous state is restored, so an
    /// Unknown outcome is never forgotten just because a re-read failed.
    /// </summary>
    public async Task ReleaseAsync(BillingClaimHandle handle, bool deleteClaim)
    {
        if (deleteClaim || handle.IsNew || handle.PreviousState is null)
        {
            await DeleteAsync(handle);
            return;
        }

        var previousState = handle.PreviousState.Value;
        await UpdateAsync(handle, claim => claim.Restore(previousState, handle.PreviousProviderId, _clock.GetUtcNow()));
    }

    /// <summary>
    /// Records an Unknown claim as Completed once a provider read shows the write landed. A no-op unless the
    /// claim is still Unknown; the concurrency token stops it from overwriting a claim someone just took.
    /// </summary>
    public async Task SettleUnknownAsync(string key, int providerId)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var claim = await db.BillingClaims.SingleOrDefaultAsync(c => c.Key == key, CancellationToken.None);
        if (claim is null || claim.State != BillingClaimState.Unknown)
        {
            return;
        }

        claim.MarkCompleted(providerId, _clock.GetUtcNow());
        try
        {
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Someone took the claim over in the meantime; their outcome wins.
        }
    }

    public async Task<BillingClaim?> FindAsync(string key, CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        return await db.BillingClaims.AsNoTracking().SingleOrDefaultAsync(c => c.Key == key, cancellationToken);
    }

    public async Task<IReadOnlyList<BillingClaim>> ListByPrefixAsync(string keyPrefix, CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        return await db.BillingClaims.AsNoTracking().Where(c => c.Key.StartsWith(keyPrefix)).ToListAsync(cancellationToken);
    }

    private async Task<bool> TryInsertAsync(BillingClaim claim, CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        db.BillingClaims.Add(claim);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
        {
            // SQL Server: primary-key violation surfaces as DbUpdateException.
            // EF InMemory: a duplicate key on insert surfaces as ArgumentException ("An item with the same key
            // has already been added") — observed live and pinned by a test.
            return false;
        }
    }

    // Result-recording writes run after the provider call and must not be skipped because the caller went
    // away, so they deliberately ignore the request's cancellation token.
    private async Task UpdateAsync(BillingClaimHandle handle, Action<BillingClaim> mutate)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var claim = await db.BillingClaims.SingleOrDefaultAsync(c => c.Key == handle.Key, CancellationToken.None);
        if (claim is null || claim.Version != handle.Version)
        {
            _logger.LogWarning("Billing claim {ClaimKey} is no longer held by this request; result not recorded", handle.Key);
            return;
        }

        mutate(claim);
        try
        {
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateConcurrencyException)
        {
            _logger.LogWarning("Billing claim {ClaimKey} changed concurrently; result not recorded", handle.Key);
        }
    }

    private async Task DeleteAsync(BillingClaimHandle handle)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var claim = await db.BillingClaims.SingleOrDefaultAsync(c => c.Key == handle.Key, CancellationToken.None);
        if (claim is null || claim.Version != handle.Version)
        {
            return;
        }

        db.BillingClaims.Remove(claim);
        try
        {
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateConcurrencyException)
        {
            _logger.LogWarning("Billing claim {ClaimKey} changed concurrently; not released", handle.Key);
        }
    }
}

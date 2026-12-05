using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Claim -> provider call -> record the result. The claim is a row whose primary key the store refuses to insert
/// twice, so a second identical request never reaches Mindbody: it waits (bounded by the caller's token) for the
/// first one's result and answers with it.
/// </summary>
public sealed class StudioClaims
{
    /// <summary>A claim still Pending after this long is treated as abandoned (the owner died) and is re-settled.</summary>
    private static readonly TimeSpan StalePending = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(250);

    private readonly CatalogContext _db;
    private readonly ILogger<StudioClaims> _logger;

    public StudioClaims(CatalogContext db, ILogger<StudioClaims> logger)
    {
        _db = db;
        _logger = logger;
    }

    public sealed record Outcome(string Result, string? Data);

    public Task<StudioClaim?> FindAsync(string key, CancellationToken ct) =>
        _db.StudioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);

    public Task<StudioClaim?> FindSettledAsync(string key, CancellationToken ct) =>
        _db.StudioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key && c.Status == StudioClaim.Settled, ct);

    /// <summary>Removes a claim (a booking that was cancelled can be booked again).</summary>
    public async Task RemoveAsync(string key)
    {
        var row = await _db.StudioClaims.FirstOrDefaultAsync(c => c.Key == key);
        if (row is null)
        {
            return;
        }
        _db.StudioClaims.Remove(row);
        try { await _db.SaveChangesAsync(); }
        catch (DbUpdateConcurrencyException) { /* already gone */ }
        _db.ChangeTracker.Clear();
    }

    public async Task RemoveByResultAsync(string kind, string clientKey, string result)
    {
        var keys = await _db.StudioClaims.AsNoTracking()
            .Where(c => c.Kind == kind && c.ClientKey == clientKey && c.Result == result)
            .Select(c => c.Key).ToListAsync();
        foreach (var key in keys)
        {
            await RemoveAsync(key);
        }
    }

    /// <summary>
    /// Runs <paramref name="work"/> once per key. <paramref name="settle"/> re-reads the provider to find what an
    /// earlier, uncertain attempt left behind (null when nothing is there). <paramref name="stillValid"/> lets a
    /// settled claim be discarded when what it recorded no longer holds at the provider.
    /// </summary>
    public async Task<Outcome> RunAsync(
        string key, string kind, string clientKey,
        Func<CancellationToken, Task<Outcome>> work,
        Func<CancellationToken, Task<Outcome?>> settle,
        Func<StudioClaim, CancellationToken, Task<bool>>? stillValid,
        CancellationToken ct)
    {
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var now = DateTime.UtcNow;
                var claim = new StudioClaim
                {
                    Key = key, Kind = kind, ClientKey = clientKey, Status = StudioClaim.Pending,
                    ClaimedAtUtc = now, UpdatedAtUtc = now,
                };

                _db.StudioClaims.Add(claim);
                try
                {
                    await _db.SaveChangesAsync(ct);
                }
                catch (Exception ex) when (ex is DbUpdateException or ArgumentException) // the in-memory store throws the latter
                {
                    // The store refused the second claim: someone else owns (or owned) this write.
                    _db.Entry(claim).State = EntityState.Detached;
                    var waited = await WaitAsync(key, settle, stillValid, ct);
                    if (waited is not null)
                    {
                        return waited;
                    }
                    continue; // the claim vanished (released): take it ourselves
                }

                return await OwnAsync(claim, work, settle, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw StudioException.Conflict("studio_in_progress", "The same request is still being processed; send it again in a moment.");
        }
    }

    private async Task<Outcome> OwnAsync(StudioClaim claim, Func<CancellationToken, Task<Outcome>> work, Func<CancellationToken, Task<Outcome?>> settle, CancellationToken ct)
    {
        try
        {
            var outcome = await work(ct);
            await MarkSettledAsync(claim, outcome);
            return outcome;
        }
        catch (UnknownOutcomeException)
        {
            // The write may have landed: look for it before reporting anything.
            Outcome? found = null;
            try { found = await settle(ct); }
            catch (Exception ex) when (ex is StudioException or OperationCanceledException) { /* still unknown */ }

            if (found is not null)
            {
                await MarkSettledAsync(claim, found);
                return found;
            }
            await MarkAsync(claim, StudioClaim.Unknown);
            throw StudioException.Upstream("studio_outcome_unknown", "The studio system did not confirm the request; send it again to settle it.");
        }
        catch (OperationCanceledException)
        {
            await MarkAsync(claim, StudioClaim.Unknown);
            throw;
        }
        catch (Exception)
        {
            // The provider refused (or we failed before it): release so the caller can try again.
            await ReleaseAsync(claim);
            throw;
        }
    }

    private async Task<Outcome?> WaitAsync(
        string key, Func<CancellationToken, Task<Outcome?>> settle, Func<StudioClaim, CancellationToken, Task<bool>>? stillValid, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var existing = await FindAsync(key, ct);
            if (existing is null)
            {
                return null;
            }

            if (existing.Status == StudioClaim.Settled)
            {
                if (stillValid is null || await stillValid(existing, ct))
                {
                    return new Outcome(existing.Result ?? "", existing.Data);
                }
                await RemoveAsync(key);
                return null;
            }

            var stale = existing.Status == StudioClaim.Unknown || DateTime.UtcNow - existing.UpdatedAtUtc > StalePending;
            if (stale)
            {
                var found = await settle(ct);
                if (found is not null)
                {
                    var row = await _db.StudioClaims.FirstOrDefaultAsync(c => c.Key == key, ct);
                    if (row is not null)
                    {
                        await MarkSettledAsync(row, found);
                    }
                    return found;
                }
                await RemoveAsync(key);
                return null;
            }

            await Task.Delay(Poll, ct);
        }
    }

    private async Task MarkSettledAsync(StudioClaim claim, Outcome outcome)
    {
        claim.Status = StudioClaim.Settled;
        claim.Result = outcome.Result;
        claim.Data = outcome.Data;
        claim.UpdatedAtUtc = DateTime.UtcNow;
        await SaveQuietlyAsync();
    }

    private async Task MarkAsync(StudioClaim claim, string status)
    {
        claim.Status = status;
        claim.UpdatedAtUtc = DateTime.UtcNow;
        await SaveQuietlyAsync();
    }

    private async Task ReleaseAsync(StudioClaim claim)
    {
        if (_db.Entry(claim).State != EntityState.Detached)
        {
            _db.StudioClaims.Remove(claim);
        }
        await SaveQuietlyAsync();
    }

    private async Task SaveQuietlyAsync()
    {
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateException ex)
        {
            _logger.LogError(ex, "Could not record the state of a studio claim");
            throw;
        }
    }
}

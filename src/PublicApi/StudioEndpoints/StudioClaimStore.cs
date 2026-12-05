using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Runs a Mindbody write at most once per claim key, even when the mobile app sends the request again
/// or two requests race. Order: claim (insert, primary key refuses the second) -> Mindbody call -> record the result.
/// </summary>
public class StudioClaimStore
{
    /// <summary>A claim still Pending after this long was abandoned (crash, dropped request): it is settled and may be taken over.</summary>
    private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(400);

    private readonly CatalogContext _db;
    private readonly ILogger<StudioClaimStore> _logger;

    public StudioClaimStore(CatalogContext db, ILogger<StudioClaimStore> logger)
    {
        _db = db;
        _logger = logger;
    }

    /// <summary>The stored result of a finished claim, or null.</summary>
    public async Task<string?> GetDoneResultAsync(string key, CancellationToken ct)
    {
        var claim = await _db.StudioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
        return claim is { State: StudioClaim.Done } ? claim.Result : null;
    }

    public async Task ReleaseAsync(string key)
    {
        var claim = await _db.StudioClaims.FirstOrDefaultAsync(c => c.Key == key);
        if (claim == null)
            return;
        _db.StudioClaims.Remove(claim);
        try
        {
            await _db.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            // someone else released or took it over; nothing left to do
        }
        finally
        {
            _db.ChangeTracker.Clear();
        }
    }

    /// <summary>
    /// Performs <paramref name="work"/> once for <paramref name="key"/>.
    /// </summary>
    /// <param name="work">The Mindbody write; returns the id it produced.</param>
    /// <param name="settle">Re-reads Mindbody for the write's reference; returns the id if the write landed, else null.</param>
    /// <param name="trustDone">A finished claim is the answer without re-reading (the client mapping); otherwise it is verified with <paramref name="settle"/>.</param>
    public async Task<string> RunAsync(string key, Func<CancellationToken, Task<string>> work,
        Func<CancellationToken, Task<string?>> settle, bool trustDone, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + MaxWait;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var now = DateTimeOffset.UtcNow;
            var claim = new StudioClaim { Key = key, State = StudioClaim.Pending, CreatedAt = now, UpdatedAt = now };
            _db.StudioClaims.Add(claim);
            var inserted = true;
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
            {
                // the second claim is refused by the primary key (the in-memory provider raises ArgumentException for it)
                inserted = false;
                _db.ChangeTracker.Clear();
            }

            if (inserted)
                return await ExecuteAsync(claim, work, settle, ct);

            var existing = await _db.StudioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
            if (existing == null)
                continue; // released in between: claim again

            if (existing.State == StudioClaim.Done)
            {
                if (trustDone && existing.Result != null)
                    return existing.Result;
                var found = await SettleAsync(settle);
                if (found != null)
                    return found;
                // Done here but gone at Mindbody (cancelled elsewhere): this request is a new one
                var owned = await TakeOverAsync(key, existing.Version);
                if (owned != null)
                    return await ExecuteAsync(owned, work, settle, ct);
                continue;
            }

            var age = DateTimeOffset.UtcNow - existing.UpdatedAt;
            if (age >= StaleAfter)
            {
                var found = await SettleAsync(settle);
                if (found != null)
                {
                    await CompleteAsync(key, existing.Version, found);
                    return found;
                }

                var owned = await TakeOverAsync(key, existing.Version);
                if (owned != null)
                    return await ExecuteAsync(owned, work, settle, ct);
                continue;
            }

            // The first request is still running: wait for it so the app's retry gets the same answer.
            if (DateTimeOffset.UtcNow >= deadline)
                throw StudioException.Conflict("The same request is still being processed, try again shortly.");
            await Task.Delay(Poll, ct);
        }
    }

    private async Task<string> ExecuteAsync(StudioClaim claim, Func<CancellationToken, Task<string>> work,
        Func<CancellationToken, Task<string?>> settle, CancellationToken ct)
    {
        string result;
        try
        {
            result = await work(ct);
        }
        catch (StudioException ex) when (!ex.OutcomeUnknown)
        {
            // Mindbody refused the call: nothing was written, release the claim
            await ReleaseAsync(claim.Key);
            throw;
        }
        catch (StudioException ex)
        {
            // The write may have landed: settle it by re-reading before answering
            string? found;
            try
            {
                found = await settle(CancellationToken.None);
            }
            catch (StudioException)
            {
                _logger.LogError("Claim {Key} left Pending: the write's outcome could not be settled", claim.Key);
                throw new StudioException(503, "The studio did not confirm the request yet; sending it again is safe.", inner: ex);
            }

            if (found == null)
            {
                await ReleaseAsync(claim.Key);
                throw new StudioException(503, "The studio did not take the request; try again.", inner: ex);
            }

            result = found;
        }
        catch (OperationCanceledException)
        {
            // the caller went away mid-write: the claim stays Pending and the next request settles it
            throw;
        }

        await CompleteAsync(claim.Key, claim.Version, result);
        return result;
    }

    private async Task<string?> SettleAsync(Func<CancellationToken, Task<string?>> settle)
    {
        try
        {
            return await settle(CancellationToken.None);
        }
        catch (StudioException ex)
        {
            throw new StudioException(503, "The studio could not confirm the earlier request yet; try again shortly.", inner: ex);
        }
    }

    private async Task CompleteAsync(string key, Guid expectedVersion, string result)
    {
        _db.ChangeTracker.Clear();
        var claim = await _db.StudioClaims.FirstOrDefaultAsync(c => c.Key == key);
        if (claim == null)
        {
            _db.StudioClaims.Add(new StudioClaim
            {
                Key = key, State = StudioClaim.Done, Result = result,
                CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
            });
        }
        else
        {
            claim.State = StudioClaim.Done;
            claim.Result = result;
            claim.UpdatedAt = DateTimeOffset.UtcNow;
            claim.Version = Guid.NewGuid();
        }

        try
        {
            await _db.SaveChangesAsync();
        }
        catch (DbUpdateException ex)
        {
            _logger.LogWarning(ex, "Could not record the result of claim {Key}", key);
        }
        finally
        {
            _db.ChangeTracker.Clear();
        }
    }

    private async Task<StudioClaim?> TakeOverAsync(string key, Guid expectedVersion)
    {
        _db.ChangeTracker.Clear();
        var claim = await _db.StudioClaims.FirstOrDefaultAsync(c => c.Key == key);
        if (claim == null || claim.Version != expectedVersion)
            return null;
        claim.State = StudioClaim.Pending;
        claim.Result = null;
        claim.UpdatedAt = DateTimeOffset.UtcNow;
        claim.Version = Guid.NewGuid();
        try
        {
            await _db.SaveChangesAsync();
            return claim;
        }
        catch (DbUpdateException)
        {
            // DbUpdateConcurrencyException: another request took it over first
            _db.ChangeTracker.Clear();
            return null;
        }
    }
}

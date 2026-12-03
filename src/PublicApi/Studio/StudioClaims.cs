using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Claim → Mindbody call → record the result on the claim. The claim is a row whose primary key is built from what
/// the request is for; the store refuses a second insert, so a repeated request (a double tap, the mobile app's
/// retry, another instance) never reaches Mindbody. The second caller waits for the first and gets its answer.
/// </summary>
public sealed class StudioClaims
{
    /// <summary>How long a settled booking claim answers repeats of the same request.</summary>
    public static readonly TimeSpan ReplayWindow = TimeSpan.FromMinutes(10);
    /// <summary>An InProgress claim older than this belonged to a request that died.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan PollEvery = TimeSpan.FromMilliseconds(200);

    private readonly IServiceScopeFactory _scopes;
    private readonly TimeProvider _time;
    private readonly ILogger<StudioClaims> _logger;

    public StudioClaims(IServiceScopeFactory scopes, ILogger<StudioClaims> logger, TimeProvider? time = null)
    {
        _scopes = scopes;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>
    /// Run <paramref name="action"/> at most once for <paramref name="key"/>. <paramref name="reference"/> is stored on the
    /// claim (what a later reconcile needs). <paramref name="reconcile"/> re-reads Mindbody and returns the settled result,
    /// or null when Mindbody shows the write did not happen. <paramref name="replayWindow"/> null = the claim never expires.
    /// </summary>
    public async Task<string> RunOnceAsync(string key, string reference, TimeSpan? replayWindow,
        Func<CancellationToken, Task<string>> action,
        Func<string, CancellationToken, Task<string?>> reconcile,
        CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();

            if (await TryClaimAsync(key, reference, ct))
                return await OwnAsync(key, reference, action, reconcile, ct);

            // The store refused the second claim: wait for the first one to settle and answer with its result.
            var row = await ReadAsync(key, ct);
            if (row is null) continue; // released between our insert and our read: claim again

            var age = _time.GetUtcNow().UtcDateTime - row.UpdatedUtc;
            switch (row.Status)
            {
                case StudioClaim.Succeeded when replayWindow is null || age < replayWindow:
                    return row.ResultJson ?? "{}";

                case StudioClaim.Succeeded: // an old, finished booking: a new request is a new booking
                    await DeleteAsync(key, StudioClaim.Succeeded, ct);
                    continue;

                case StudioClaim.InProgress when age < StaleAfter:
                    await Task.Delay(PollEvery, ct);
                    continue;

                default: // Unknown, or an InProgress claim whose owner died: settle it from Mindbody before anything else
                    var settled = await SettleAsync(row, reconcile, ct);
                    if (settled is not null) return settled;
                    continue;
            }
        }
    }

    private async Task<string> OwnAsync(string key, string reference,
        Func<CancellationToken, Task<string>> action, Func<string, CancellationToken, Task<string?>> reconcile, CancellationToken ct)
    {
        try
        {
            var result = await action(ct);
            await SetAsync(key, StudioClaim.Succeeded, result, CancellationToken.None);
            return result;
        }
        catch (StudioAmbiguousWriteException ex)
        {
            // The connection failed after Mindbody may have acted: settle it here, in the failing write's own catch.
            _logger.LogWarning("Studio write {Key} has an unknown outcome; re-reading Mindbody.", Redact(key));
            string? found = null;
            var reread = false;
            try
            {
                using var fresh = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                found = await reconcile(reference, fresh.Token);
                reread = true;
            }
            catch (Exception rex) when (rex is StudioException or StudioAmbiguousWriteException or OperationCanceledException)
            {
                _logger.LogWarning("Re-read after an unknown outcome failed for {Key}.", Redact(key));
            }

            if (found is not null)
            {
                await SetAsync(key, StudioClaim.Succeeded, found, CancellationToken.None);
                return found;
            }
            if (reread)
            {
                // Mindbody shows nothing happened: release the claim, the caller may ask again.
                await DeleteAsync(key, null, CancellationToken.None);
                throw StudioException.Unavailable("The studio service did not answer; nothing was booked. Please try again.", ex);
            }
            await SetAsync(key, StudioClaim.Unknown, null, CancellationToken.None);
            throw StudioException.Conflict("The request is still being confirmed with the studio, try again shortly.");
        }
        catch (OperationCanceledException)
        {
            // Our own budget ran out before Mindbody answered: that is also an unknown outcome.
            await SetAsync(key, StudioClaim.Unknown, null, CancellationToken.None);
            throw StudioException.Conflict("The request is still being confirmed with the studio, try again shortly.");
        }
        catch (Exception)
        {
            // A definite refusal (or a failure before anything was sent): release the claim.
            await DeleteAsync(key, null, CancellationToken.None);
            throw;
        }
    }

    /// <summary>Settle an Unknown/stale claim from Mindbody. Returns the result, or null after releasing the claim (retry), or throws 409.</summary>
    public async Task<string?> SettleAsync(StudioClaim row, Func<string, CancellationToken, Task<string?>> reconcile, CancellationToken ct)
    {
        string? found;
        try
        {
            found = await reconcile(row.ResultJson ?? string.Empty, ct);
        }
        catch (Exception ex) when (ex is StudioException or StudioAmbiguousWriteException)
        {
            throw StudioException.Conflict("The request is still being confirmed with the studio, try again shortly.");
        }
        if (found is not null)
        {
            await SetAsync(row.ClaimKey, StudioClaim.Succeeded, found, CancellationToken.None);
            return found;
        }
        await DeleteAsync(row.ClaimKey, row.Status, CancellationToken.None);
        return null;
    }

    public async Task<StudioClaim?> ReadAsync(string key, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        return await db.StudioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.ClaimKey == key, ct);
    }

    /// <summary>The claim is a row insert: the store's primary key refuses the second one.</summary>
    private async Task<bool> TryClaimAsync(string key, string reference, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var now = _time.GetUtcNow().UtcDateTime;
        db.StudioClaims.Add(new StudioClaim { ClaimKey = key, Status = StudioClaim.InProgress, ResultJson = reference, CreatedUtc = now, UpdatedUtc = now });
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException) // the in-memory store raises ArgumentException
        {
            // Only a refused duplicate is "someone else holds it": anything else must not be mistaken for it.
            using var check = _scopes.CreateScope();
            var db2 = check.ServiceProvider.GetRequiredService<CatalogContext>();
            if (await db2.StudioClaims.AsNoTracking().AnyAsync(c => c.ClaimKey == key, ct)) return false;
            throw;
        }
    }

    private async Task SetAsync(string key, string status, string? result, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var row = await db.StudioClaims.FirstOrDefaultAsync(c => c.ClaimKey == key, ct);
        if (row is null) return;
        row.Status = status;
        // Unknown keeps the stored reference so a later reconcile can still use it.
        if (result is not null) row.ResultJson = result;
        row.UpdatedUtc = _time.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(ct);
    }

    public async Task DeleteAsync(string key, string? onlyIfStatus, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var row = await db.StudioClaims.FirstOrDefaultAsync(c => c.ClaimKey == key, ct);
        if (row is null || (onlyIfStatus is not null && row.Status != onlyIfStatus)) return;
        db.StudioClaims.Remove(row);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { /* someone else already removed it */ }
    }

    public async Task<System.Collections.Generic.List<StudioClaim>> UnsettledAsync(CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var staleBefore = _time.GetUtcNow().UtcDateTime - StaleAfter;
        return await db.StudioClaims.AsNoTracking()
            .Where(c => c.Status == StudioClaim.Unknown || (c.Status == StudioClaim.InProgress && c.UpdatedUtc < staleBefore))
            .ToListAsync(ct);
    }

    private static string Redact(string key) => key.Split(':')[0];
}

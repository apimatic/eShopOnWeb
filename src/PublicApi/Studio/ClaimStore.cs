using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The recorded outcome of one logical write; replayed verbatim to every identical request.</summary>
public record StudioResult(int Status, string Json);

/// <summary>
/// Duplicate prevention. A claim is an insert-or-fail row (primary key = the claim key) in the catalog
/// database, made before the Mindbody call. The request that owns the claim does the work and records its
/// result; an identical request waits for that result and returns it as its own success.
/// </summary>
public class ClaimStore
{
    /// <summary>A pending claim untouched for this long belonged to a crashed owner and may be taken over.</summary>
    public static readonly TimeSpan StalePending = TimeSpan.FromSeconds(90);

    /// <summary>A finished claim is replayed only this long; after that the work re-checks Mindbody itself,
    /// so a legitimate later request (re-booking a cancelled class) is never refused by an old claim.</summary>
    public static readonly TimeSpan ReplayWindow = TimeSpan.FromMinutes(10);

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<ClaimStore> _logger;
    private readonly TimeProvider _time;

    public ClaimStore(IServiceScopeFactory scopes, ILogger<ClaimStore> logger, TimeProvider? time = null)
    {
        _scopes = scopes;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>
    /// claim -> work -> record result. If the claim is held, wait for the holder's result and return it;
    /// if the holder releases (it failed) proceed as the holder ourselves.
    /// </summary>
    public async Task<StudioResult> RunAsync(string key, Func<Task<StudioResult>> work, CancellationToken ct)
    {
        while (true)
        {
            var owner = Guid.NewGuid();
            if (await TryClaimAsync(key, owner))
            {
                try
                {
                    var result = await work();
                    await CompleteAsync(key, owner, result);
                    return result;
                }
                catch
                {
                    // The provider refused, or we could not settle the outcome: free the key so the
                    // retry (which re-reads Mindbody first) can proceed.
                    await ReleaseAsync(key, owner);
                    throw;
                }
            }

            var replay = await WaitAsync(key, ct);
            if (replay != null) return replay;
            // released: loop and try to claim it ourselves
        }
    }

    private async Task<bool> TryClaimAsync(string key, Guid owner)
    {
        for (var pass = 0; pass < 2; pass++)
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
            var now = _time.GetUtcNow().UtcDateTime;
            db.StudioClaims.Add(new StudioClaim
            {
                ClaimKey = key,
                State = "Pending",
                OwnerId = owner,
                CreatedUtc = now,
                UpdatedUtc = now,
            });
            try
            {
                await db.SaveChangesAsync(CancellationToken.None);
                return true;
            }
            catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
            {
                // Someone holds it. Take it over only if it is stale or an old finished claim.
                db.ChangeTracker.Clear();
                if (pass == 0 && await TryExpireAsync(key)) continue;
                return false;
            }
        }
        return false;
    }

    private async Task<bool> TryExpireAsync(string key)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var existing = await db.StudioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.ClaimKey == key);
        if (existing == null) return true; // released in between
        var age = _time.GetUtcNow().UtcDateTime - existing.UpdatedUtc;
        var expired = existing.State == "Done" ? age > ReplayWindow : age > StalePending;
        if (!expired) return false;
        _logger.LogWarning("Taking over {State} claim {Key} aged {Age}", existing.State, key, age);
        return await DeleteAsync(key, existing.OwnerId);
    }

    private async Task<bool> DeleteAsync(string key, Guid owner)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var row = await db.StudioClaims.FirstOrDefaultAsync(c => c.ClaimKey == key && c.OwnerId == owner);
        if (row == null) return true;
        db.StudioClaims.Remove(row);
        try
        {
            await db.SaveChangesAsync(CancellationToken.None);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            return true; // already gone
        }
    }

    private async Task CompleteAsync(string key, Guid owner, StudioResult result)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var row = await db.StudioClaims.FirstOrDefaultAsync(c => c.ClaimKey == key && c.OwnerId == owner);
        if (row == null) return;
        row.State = "Done";
        row.ResultStatus = result.Status;
        row.ResultJson = result.Json;
        row.UpdatedUtc = _time.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(CancellationToken.None);
    }

    /// <summary>Frees a claim (the provider refused, or the owner could not finish) so the key is usable again.</summary>
    public async Task ReleaseAsync(string key, Guid owner)
    {
        try
        {
            await DeleteAsync(key, owner);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not release claim {Key}", key);
        }
    }

    /// <summary>Drops a finished claim, e.g. when a shopper cancels the booking it recorded.</summary>
    public async Task ForgetAsync(string key)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var row = await db.StudioClaims.FirstOrDefaultAsync(c => c.ClaimKey == key && c.State == "Done");
        if (row == null) return;
        db.StudioClaims.Remove(row);
        try { await db.SaveChangesAsync(CancellationToken.None); } catch (DbUpdateConcurrencyException) { }
    }

    /// <summary>Waits for the holder's result. Null means the claim was released or went stale.</summary>
    private async Task<StudioResult?> WaitAsync(string key, CancellationToken ct)
    {
        while (true)
        {
            using (var scope = _scopes.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
                var row = await db.StudioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.ClaimKey == key, CancellationToken.None);
                if (row == null) return null;
                var age = _time.GetUtcNow().UtcDateTime - row.UpdatedUtc;
                if (row.State == "Done")
                    return age > ReplayWindow ? null : new StudioResult(row.ResultStatus, row.ResultJson ?? "{}");
                if (age > StalePending) return null;
            }
            try
            {
                await Task.Delay(PollInterval, ct);
            }
            catch (OperationCanceledException)
            {
                throw new StudioException(503, "The request is still being processed; try again shortly.");
            }
        }
    }
}

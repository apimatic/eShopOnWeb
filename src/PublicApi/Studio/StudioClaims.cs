using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.Studio;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Claim → Mindbody call → record result. The claim is an insert-or-fail write on the primary key of
/// <see cref="StudioClaim"/> in the app's own store, so two identical requests (a mobile retry, two instances)
/// produce one Mindbody write and both callers get the same success.
/// </summary>
public sealed class StudioClaims
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan PollEvery = TimeSpan.FromMilliseconds(250);
    private const string Unknown = "Unknown";

    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<StudioClaims> _logger;

    public StudioClaims(IServiceScopeFactory scopes, ILogger<StudioClaims> logger)
    {
        _scopes = scopes;
        _logger = logger;
    }

    /// <summary>
    /// Runs <paramref name="work"/> once per key. <c>recovered</c> is true when a previous holder died or left
    /// the outcome unknown: the work must then look at Mindbody before writing.
    /// </summary>
    public async Task<T> RunAsync<T>(string key, Func<bool, Task<T>> work, CancellationToken ct) where T : class
    {
        var recovered = false;
        while (true)
        {
            ct.ThrowIfCancellationRequested();

            if (await TryInsertAsync(key, ct))
                return await ExecuteAsync(key, recovered, work);

            var existing = await ReadAsync(key, ct);
            if (existing == null)
                continue; // released in between: try to claim again

            if (existing.Status == StudioClaimStatus.Done && existing.Result != null)
            {
                _logger.LogInformation("Duplicate request for {Key}: returning the recorded result", Redact(key));
                return JsonSerializer.Deserialize<T>(existing.Result)!;
            }

            var stale = existing.Status == StudioClaimStatus.Pending && DateTimeOffset.UtcNow - existing.ClaimedAt > StaleAfter;
            if (existing.Status == Unknown || stale)
            {
                _logger.LogWarning("Taking over claim {Key} ({Status})", Redact(key), existing.Status);
                if (await RemoveAsync(key, existing.Status, ct))
                    recovered = true;
                continue;
            }

            await Task.Delay(PollEvery, ct); // the first request is in flight: wait for its result
        }
    }

    private async Task<T> ExecuteAsync<T>(string key, bool recovered, Func<bool, Task<T>> work) where T : class
    {
        try
        {
            var result = await work(recovered);
            await CompleteAsync(key, JsonSerializer.Serialize(result));
            return result;
        }
        catch (StudioUnknownOutcomeException)
        {
            await SetStatusAsync(key, Unknown);
            throw new StudioException(503, "The studio did not confirm the request; please try again.");
        }
        catch
        {
            await ReleaseAsync(key); // the provider refused (or we failed before writing): free the key
            throw;
        }
    }

    /// <summary>The recorded result of an identical request that already succeeded, if any.</summary>
    public async Task<T?> TryGetDoneAsync<T>(string key, CancellationToken ct) where T : class
    {
        var row = await ReadAsync(key, ct);
        return row is { Status: StudioClaimStatus.Done, Result: not null } ? JsonSerializer.Deserialize<T>(row.Result) : null;
    }

    public async Task ReleaseAsync(string key)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var row = await db.StudioClaims.FindAsync(key);
        if (row != null)
        {
            db.StudioClaims.Remove(row);
            try { await db.SaveChangesAsync(); } catch (DbUpdateException) { }
        }
    }

    private async Task<bool> TryInsertAsync(string key, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        try
        {
            db.StudioClaims.Add(new StudioClaim { Key = key, Status = StudioClaimStatus.Pending, ClaimedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            return false; // the primary key refused a second claim
        }
    }

    private async Task<StudioClaim?> ReadAsync(string key, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        return await db.StudioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
    }

    private async Task<bool> RemoveAsync(string key, string expectedStatus, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var row = await db.StudioClaims.FirstOrDefaultAsync(c => c.Key == key && c.Status == expectedStatus, ct);
        if (row == null) return false;
        db.StudioClaims.Remove(row);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            return false; // someone else took it over first
        }
    }

    private async Task CompleteAsync(string key, string result)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var row = await db.StudioClaims.FindAsync(key);
        if (row == null)
        {
            db.StudioClaims.Add(new StudioClaim { Key = key, ClaimedAt = DateTimeOffset.UtcNow });
            row = db.StudioClaims.Local.First(c => c.Key == key);
        }
        row.Status = StudioClaimStatus.Done;
        row.Result = result;
        await db.SaveChangesAsync();
    }

    private async Task SetStatusAsync(string key, string status)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var row = await db.StudioClaims.FindAsync(key);
        if (row == null) return;
        row.Status = status;
        await db.SaveChangesAsync();
    }

    private static string Redact(string key)
    {
        var i = key.IndexOf(':');
        return i < 0 ? key : key[..i];
    }
}

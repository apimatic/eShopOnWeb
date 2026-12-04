using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Data.Studio;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Claim -> call -> record. The claim is a row whose primary key is the claim key, so the store itself refuses
/// the second caller; that caller waits for the first to settle and answers with the first one's result.
/// </summary>
public sealed class ClaimStore
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);
    /// <summary>A claim still unsettled after this long belongs to a crashed instance and may be taken over.</summary>
    private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(90);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly IServiceScopeFactory _scopes;
    private readonly TimeProvider _time;
    private readonly ILogger<ClaimStore> _logger;

    public ClaimStore(IServiceScopeFactory scopes, TimeProvider time, ILogger<ClaimStore> logger)
    {
        _scopes = scopes;
        _time = time;
        _logger = logger;
    }

    /// <summary>
    /// Runs <paramref name="work"/> at most once per <paramref name="key"/>; every identical request, however many and
    /// from wherever, answers with the result of the one run.
    /// </summary>
    public async Task<T> RunOnceAsync<T>(string key, string owner, Func<CancellationToken, Task<T>> work, CancellationToken ct)
        where T : class
    {
        while (true)
        {
            if (await TryClaimAsync(key, owner, ct))
            {
                T result;
                try
                {
                    result = await work(ct);
                }
                catch
                {
                    // Mindbody refused (or the call failed with its outcome settled as "did not happen"): free the claim.
                    await ReleaseAsync(key);
                    throw;
                }

                await CompleteAsync(key, JsonSerializer.Serialize(result, Json));
                return result;
            }

            var settled = await WaitSettledAsync(key, ct);
            if (settled is not null) return JsonSerializer.Deserialize<T>(settled, Json)!;
            // The first caller was refused and released its claim: take it and make the call ourselves.
        }
    }

    /// <summary>The recorded result when the claim is already settled, without waiting.</summary>
    public async Task<T?> PeekAsync<T>(string key, CancellationToken ct) where T : class
    {
        using var scope = _scopes.CreateScope();
        var ctx = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var claim = await ctx.StudioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
        return claim is { State: StudioClaim.Done, ResultJson: not null }
            ? JsonSerializer.Deserialize<T>(claim.ResultJson, Json)
            : null;
    }

    public async Task DeleteAsync(string key)
    {
        await ReleaseAsync(key);
    }

    private async Task<bool> TryClaimAsync(string key, string owner, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var ctx = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        ctx.StudioClaims.Add(new StudioClaim
        {
            Key = key,
            Owner = owner,
            State = StudioClaim.Claiming,
            UpdatedUtc = _time.GetUtcNow().UtcDateTime,
        });
        try
        {
            await ctx.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The key is taken (a duplicate key surfaces as DbUpdateException on SqlServer and as ArgumentException on the
            // in-memory store). Make sure that is why, rather than hiding a real store failure.
            ctx.ChangeTracker.Clear();
            if (await ctx.StudioClaims.AsNoTracking().AnyAsync(c => c.Key == key, CancellationToken.None))
                return false;
            throw;
        }
    }

    /// <returns>The result JSON once settled; null when the claim is gone (released) and can be taken again.</returns>
    private async Task<string?> WaitSettledAsync(string key, CancellationToken ct)
    {
        while (true)
        {
            StudioClaim? claim;
            using (var scope = _scopes.CreateScope())
            {
                var ctx = scope.ServiceProvider.GetRequiredService<CatalogContext>();
                claim = await ctx.StudioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
            }

            if (claim is null) return null;
            if (claim.State == StudioClaim.Done && claim.ResultJson is not null) return claim.ResultJson;

            if (_time.GetUtcNow().UtcDateTime - claim.UpdatedUtc > StaleAfter)
            {
                _logger.LogWarning("Taking over a stale studio claim");
                if (await TakeOverAsync(claim)) return null;
            }

            try
            {
                await Task.Delay(PollInterval, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // The request budget ran out while the first request is still working: still in progress, not failed.
                throw new StudioException(409, "The same request is still being processed; try again shortly.");
            }
        }
    }

    private async Task<bool> TakeOverAsync(StudioClaim stale)
    {
        using var scope = _scopes.CreateScope();
        var ctx = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        ctx.StudioClaims.Attach(stale);
        ctx.StudioClaims.Remove(stale);
        try
        {
            await ctx.SaveChangesAsync();
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            return false;
        }
    }

    private async Task CompleteAsync(string key, string resultJson)
    {
        using var scope = _scopes.CreateScope();
        var ctx = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var claim = await ctx.StudioClaims.FirstAsync(c => c.Key == key);
        claim.State = StudioClaim.Done;
        claim.ResultJson = resultJson;
        claim.UpdatedUtc = _time.GetUtcNow().UtcDateTime;
        await ctx.SaveChangesAsync();
    }

    private async Task ReleaseAsync(string key)
    {
        using var scope = _scopes.CreateScope();
        var ctx = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var claim = await ctx.StudioClaims.FirstOrDefaultAsync(c => c.Key == key);
        if (claim is null) return;
        ctx.StudioClaims.Remove(claim);
        await ctx.SaveChangesAsync();
    }
}

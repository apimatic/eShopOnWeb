using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// One provider write per intent. claim (insert-or-fail on the primary key) -> run -> record the result on the claim.
/// A second request with the same key waits for the first one's result and returns it as its own success.
/// </summary>
public sealed class StudioClaimStore
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(60);

    private readonly IServiceScopeFactory _scopes;

    public StudioClaimStore(IServiceScopeFactory scopes)
    {
        _scopes = scopes;
    }

    /// <param name="key">What the request is for (user + thing), never a fresh id.</param>
    /// <param name="work">The provider write. It must itself look for an existing result first, so a takeover cannot duplicate.</param>
    public async Task<string> RunOnceAsync(string key, Func<CancellationToken, Task<string>> work, CancellationToken ct)
    {
        while (true)
        {
            if (await TryClaimAsync(key, ct))
            {
                string result;
                try
                {
                    result = await work(ct);
                }
                catch (StudioOutcomeUnknownException)
                {
                    // The write may have landed and could not be re-read: keep the claim Pending (a later request takes it
                    // over after it goes stale and re-reads provider state before writing).
                    throw;
                }
                catch (OperationCanceledException)
                {
                    throw; // stays Pending; goes stale; the takeover re-reads before writing
                }
                catch
                {
                    await ReleaseAsync(key);
                    throw;
                }

                await CompleteAsync(key, result);
                return result;
            }

            // Someone else holds the claim: wait for their result.
            while (true)
            {
                var claim = await ReadAsync(key, ct);
                if (claim == null) break; // released: try to claim it ourselves
                if (claim.Status == StudioClaim.Succeeded) return claim.Result ?? string.Empty;
                if (DateTime.UtcNow - claim.CreatedUtc > StaleAfter)
                {
                    await ReleaseAsync(key, claim.CreatedUtc);
                    break;
                }

                await Task.Delay(PollInterval, ct);
            }
        }
    }

    /// <summary>The recorded result of an earlier identical request, if it already succeeded (a retry gets the same success).</summary>
    public async Task<string?> TryGetResultAsync(string key, CancellationToken ct)
    {
        var claim = await ReadAsync(key, ct);
        return claim is { Status: StudioClaim.Succeeded } ? claim.Result : null;
    }

    /// <summary>Frees a claim (e.g. when its booking is cancelled so the shopper may book again).</summary>
    public async Task ReleaseAsync(string key, DateTime? onlyIfCreated = null)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var row = await db.StudioClaims.FirstOrDefaultAsync(c => c.Key == key);
        if (row == null || (onlyIfCreated != null && row.CreatedUtc != onlyIfCreated)) return;
        db.StudioClaims.Remove(row);
        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            // someone else already removed it
        }
    }

    private async Task<bool> TryClaimAsync(string key, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var created = DateTime.UtcNow;
        db.StudioClaims.Add(new StudioClaim { Key = key, Status = StudioClaim.Pending, CreatedUtc = created });
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            // The primary key refused it (SQL Server: DbUpdateException; in-memory: may differ). Confirm it is a duplicate.
            using var check = _scopes.CreateScope();
            var other = check.ServiceProvider.GetRequiredService<CatalogContext>();
            var existing = await other.StudioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
            if (existing != null) return false;
            throw;
        }
    }

    private async Task<StudioClaim?> ReadAsync(string key, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        return await db.StudioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
    }

    private async Task CompleteAsync(string key, string result)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var row = await db.StudioClaims.FirstAsync(c => c.Key == key);
        row.Status = StudioClaim.Succeeded;
        row.Result = result;
        await db.SaveChangesAsync();
    }
}

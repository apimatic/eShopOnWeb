using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Claim -> Maxio call -> record the result. The primary key of <see cref="MaxioOperationClaim"/> refuses the
/// second request for the same operation before it reaches Maxio; that request then waits for the first
/// to settle and answers with the first one's result.
/// </summary>
public class ClaimStore
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(2);
    private readonly IServiceScopeFactory _scopes;

    public ClaimStore(IServiceScopeFactory scopes)
    {
        _scopes = scopes;
    }

    /// <summary>
    /// Runs <paramref name="work"/> under the claim <paramref name="key"/>.
    /// With <paramref name="permanent"/> the claim stays, holding the result, and every later request for the
    /// same key is answered with it; otherwise it is released once the work has settled (and a waiting
    /// request then runs the work itself, which re-reads state and is safe to repeat).
    /// </summary>
    public async Task<T> RunAsync<T>(string key, bool permanent, Func<Task<T>> work, CancellationToken ct)
    {
        while (true)
        {
            if (await TryClaimAsync(key))
            {
                try
                {
                    var result = await work();
                    if (permanent) { await SettleAsync(key, JsonSerializer.Serialize(result)); }
                    else { await ReleaseAsync(key); }
                    return result;
                }
                catch
                {
                    await ReleaseAsync(key);
                    throw;
                }
            }

            // The store refused the claim: someone else holds it. Wait (reading, not re-claiming) until it
            // settles, is released, or has gone stale.
            while (true)
            {
                var claim = await ReadAsync(key);
                if (claim is null) { break; }                          // released: go and take it
                if (claim.Status == MaxioOperationClaim.Succeeded && permanent)
                {
                    return JsonSerializer.Deserialize<T>(claim.ResultJson!)!;
                }
                if (DateTimeOffset.UtcNow - claim.CreatedAt > StaleAfter)
                {
                    await ReleaseAsync(key);                           // a claim whose owner died: recover it
                    break;
                }
                try { await Task.Delay(PollInterval, ct); }
                catch (OperationCanceledException)
                {
                    throw new MaxioException(409, "The same request is still in progress; try again shortly.");
                }
            }
        }
    }

    private async Task<bool> TryClaimAsync(string key)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        db.MaxioOperationClaims.Add(new MaxioOperationClaim { Key = key });
        try
        {
            await db.SaveChangesAsync();
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            // The store refused the key (the in-memory provider says so with a different exception type than
            // SQL Server). Only a row that really exists makes this a refused claim; anything else is a real error.
            if (await ReadAsync(key) is null) { throw; }
            return false;
        }
    }

    private async Task<MaxioOperationClaim?> ReadAsync(string key)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        return await db.MaxioOperationClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key);
    }

    private async Task SettleAsync(string key, string resultJson)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var claim = await db.MaxioOperationClaims.FirstAsync(c => c.Key == key);
        claim.Status = MaxioOperationClaim.Succeeded;
        claim.ResultJson = resultJson;
        await db.SaveChangesAsync();
    }

    private async Task ReleaseAsync(string key)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var claim = await db.MaxioOperationClaims.FirstOrDefaultAsync(c => c.Key == key);
        if (claim is not null)
        {
            db.MaxioOperationClaims.Remove(claim);
            try { await db.SaveChangesAsync(); } catch (DbUpdateConcurrencyException) { /* already released */ }
        }
    }
}

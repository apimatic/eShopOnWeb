using System;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.Middleware;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Claims an in-flight Maxio write in the app's own database. The primary key on
/// <see cref="MaxioOperationClaim.Key"/> refuses a second concurrent claim.
/// </summary>
public class MaxioClaimStore
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(3);
    private readonly IServiceScopeFactory _scopeFactory;

    public MaxioClaimStore(IServiceScopeFactory scopeFactory)
    {
        _scopeFactory = scopeFactory;
    }

    /// <summary>Takes the claim or throws 409. Dispose the returned lease to release it.</summary>
    public async Task<IAsyncDisposable> ClaimAsync(string key, string conflictMessage)
    {
        if (await TryInsertAsync(key)) return new Lease(this, key);

        // A claim that was never released (process died mid-call) expires.
        await RemoveAsync(key, olderThan: DateTime.UtcNow - StaleAfter);
        if (await TryInsertAsync(key)) return new Lease(this, key);

        throw new ApiProblemException(409, conflictMessage);
    }

    private async Task<bool> TryInsertAsync(string key)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        db.MaxioOperationClaims.Add(new MaxioOperationClaim { Key = key, CreatedUtc = DateTime.UtcNow });
        try
        {
            await db.SaveChangesAsync();
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException or InvalidOperationException)
        {
            return false; // the store refused: someone else holds the claim
        }
    }

    private async Task RemoveAsync(string key, DateTime? olderThan = null)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var row = await db.MaxioOperationClaims.FirstOrDefaultAsync(c => c.Key == key);
        if (row is null || (olderThan.HasValue && row.CreatedUtc > olderThan.Value)) return;
        db.MaxioOperationClaims.Remove(row);
        try { await db.SaveChangesAsync(); }
        catch (DbUpdateException) { /* already released by someone else */ }
    }

    private sealed class Lease : IAsyncDisposable
    {
        private readonly MaxioClaimStore _store;
        private readonly string _key;
        public Lease(MaxioClaimStore store, string key) { _store = store; _key = key; }
        public async ValueTask DisposeAsync() => await _store.RemoveAsync(_key);
    }
}

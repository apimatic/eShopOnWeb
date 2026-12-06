using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Claims a billing operation in the app's own store (primary key on the operation key) before the
/// Maxio call, so a concurrent duplicate is refused with 409 before it reaches Maxio.
/// </summary>
public class OperationClaims
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(2);
    private readonly IServiceScopeFactory _scopes;

    public OperationClaims(IServiceScopeFactory scopes)
    {
        _scopes = scopes;
    }

    public async Task<Claim> ClaimAsync(string key, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
            db.MaxioOperationClaims.Add(new MaxioOperationClaim { Key = key, ClaimedAt = DateTimeOffset.UtcNow });
            try
            {
                await db.SaveChangesAsync(ct);
                return new Claim(this, key);
            }
            catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
            {
                // The store refused the second claim. A claim older than the stale window is a crash leftover.
                if (attempt == 0 && await RemoveIfStaleAsync(key, ct))
                    continue;
                throw new BillingException(409, "The same operation is already in progress; try again shortly.", ex);
            }
        }
        throw new BillingException(409, "The same operation is already in progress; try again shortly.");
    }

    private async Task<bool> RemoveIfStaleAsync(string key, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var existing = await db.MaxioOperationClaims.FirstOrDefaultAsync(c => c.Key == key, ct);
        if (existing == null) return true;
        if (DateTimeOffset.UtcNow - existing.ClaimedAt < StaleAfter) return false;
        db.MaxioOperationClaims.Remove(existing);
        await db.SaveChangesAsync(ct);
        return true;
    }

    private async Task ReleaseAsync(string key)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var existing = await db.MaxioOperationClaims.FirstOrDefaultAsync(c => c.Key == key);
        if (existing == null) return;
        db.MaxioOperationClaims.Remove(existing);
        await db.SaveChangesAsync();
    }

    public sealed class Claim : IAsyncDisposable
    {
        private readonly OperationClaims _owner;
        private readonly string _key;

        internal Claim(OperationClaims owner, string key)
        {
            _owner = owner;
            _key = key;
        }

        public async ValueTask DisposeAsync()
        {
            try { await _owner.ReleaseAsync(_key); }
            catch { /* a leftover claim expires after the stale window */ }
        }
    }
}

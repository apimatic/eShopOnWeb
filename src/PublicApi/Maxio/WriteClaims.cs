using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Claims taken before a Maxio write: the primary key of <see cref="MaxioWriteClaim"/> refuses a second claim.
/// Every operation runs in its own scope so a refused insert never poisons the request's context.
/// </summary>
public class WriteClaims
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(10);

    private readonly IServiceScopeFactory _scopes;

    public WriteClaims(IServiceScopeFactory scopes)
    {
        _scopes = scopes;
    }

    /// <summary>Takes the claim, or returns false when another caller holds a live one.</summary>
    public async Task<bool> TryClaimAsync(string key, CancellationToken ct)
    {
        key = Clip(key);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using (var scope = _scopes.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
                db.MaxioWriteClaims.Add(new MaxioWriteClaim { Key = key, CreatedAt = DateTimeOffset.UtcNow });
                try
                {
                    await db.SaveChangesAsync(ct);
                    return true;
                }
                catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
                {
                    // the key is already claimed
                }
            }

            // A claim left behind by a crashed process expires instead of blocking forever.
            MaxioWriteClaim? existing;
            using (var scope = _scopes.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
                existing = await db.MaxioWriteClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
            }
            if (existing != null && DateTimeOffset.UtcNow - existing.CreatedAt <= StaleAfter)
                return false;
            if (existing != null)
                await ReleaseAsync(key, ct);
        }
        return false;
    }

    public async Task ReleaseAsync(string key, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        db.MaxioWriteClaims.Remove(new MaxioWriteClaim { Key = Clip(key) });
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // already gone
        }
    }

    private static string Clip(string key) => key.Length > 450 ? key[..450] : key;
}

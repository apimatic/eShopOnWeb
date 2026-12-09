using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Insert-or-fail claims on billing writes. The primary key of <see cref="MaxioWriteClaim"/> is the claim.
/// Each operation uses its own DbContext so a refused insert never poisons another change tracker.
/// </summary>
public class MaxioClaimStore
{
    private readonly IServiceScopeFactory _scopes;

    public MaxioClaimStore(IServiceScopeFactory scopes)
    {
        _scopes = scopes;
    }

    /// <summary>True when this caller now owns the claim; false when somebody else holds it.</summary>
    public async Task<bool> TryClaimAsync(string key, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        db.MaxioWriteClaims.Add(new MaxioWriteClaim { Key = key, Status = MaxioClaimStatus.InFlight, CreatedAt = DateTimeOffset.UtcNow });
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            return false;
        }
    }

    public async Task<MaxioWriteClaim?> GetAsync(string key, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        return await db.MaxioWriteClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
    }

    public async Task CompleteAsync(string key, string resultJson)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var row = await db.MaxioWriteClaims.FirstOrDefaultAsync(c => c.Key == key);
        if (row is null) return;
        row.Status = MaxioClaimStatus.Done;
        row.ResultJson = resultJson;
        await db.SaveChangesAsync();
    }

    public async Task ReleaseAsync(string key)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var row = await db.MaxioWriteClaims.FirstOrDefaultAsync(c => c.Key == key);
        if (row is null) return;
        db.MaxioWriteClaims.Remove(row);
        await db.SaveChangesAsync();
    }
}

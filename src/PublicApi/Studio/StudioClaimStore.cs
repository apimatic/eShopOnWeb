using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Claims on studio writes, kept in the app's own database. The claim key is the primary key, so the store
/// itself refuses a second claim for the same operation. Each call uses its own short-lived context.
/// </summary>
public class StudioClaimStore
{
    private readonly IServiceScopeFactory _scopes;

    public StudioClaimStore(IServiceScopeFactory scopes) => _scopes = scopes;

    /// <summary>Inserts the claim; false when a claim with this key already exists.</summary>
    public async Task<bool> TryClaimAsync(string key, string owner, string? ref1, string? ref2, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        db.StudioClaims.Add(new StudioClaim { Key = key, Owner = owner, Ref1 = ref1, Ref2 = ref2, CreatedUtc = DateTime.UtcNow });
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            // The store refused the claim because the key is taken (SQL Server: a primary-key violation,
            // the in-memory store: a duplicate key). Anything else is a real failure.
            if (await GetAsync(key, ct) != null) return false;
            throw;
        }
    }

    public async Task<StudioClaim?> GetAsync(string key, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        return await db.StudioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
    }

    public async Task CompleteAsync(string key, string? ref1, string? ref2)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var claim = await db.StudioClaims.FirstOrDefaultAsync(c => c.Key == key);
        if (claim == null) return;
        claim.Status = StudioClaim.DONE;
        if (ref1 != null) claim.Ref1 = ref1;
        if (ref2 != null) claim.Ref2 = ref2;
        await db.SaveChangesAsync();
    }

    public async Task ReleaseAsync(string key)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var claim = await db.StudioClaims.FirstOrDefaultAsync(c => c.Key == key);
        if (claim == null) return;
        db.StudioClaims.Remove(claim);
        await db.SaveChangesAsync();
    }
}

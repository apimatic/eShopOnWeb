using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Insert-or-fail claims on a billing write, kept in the shop's own database (primary key = claim key).
/// Order for every claimed write: claim -> Maxio call -> record the result on the claim.
/// Each operation uses its own DbContext scope so a refused insert never poisons another operation.
/// </summary>
public class ClaimStore
{
    /// <summary>A claim still open after this long is abandoned and is settled from Maxio.</summary>
    public static readonly TimeSpan AbandonedAfter = TimeSpan.FromSeconds(90);

    private readonly IServiceScopeFactory _scopes;

    public ClaimStore(IServiceScopeFactory scopes)
    {
        _scopes = scopes;
    }

    /// <summary>Inserts the claim; false when another request already holds the key.</summary>
    public async Task<bool> TryClaimAsync(string key, string reference)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        db.MaxioWriteClaims.Add(new MaxioWriteClaim
        {
            ClaimKey = key,
            Reference = reference,
            Status = MaxioWriteClaim.InProgress,
            TakenAtUtc = DateTime.UtcNow,
        });
        try
        {
            await db.SaveChangesAsync();
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            return false;
        }
    }

    public async Task<MaxioWriteClaim?> GetAsync(string key)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        return await db.MaxioWriteClaims.AsNoTracking().FirstOrDefaultAsync(c => c.ClaimKey == key);
    }

    public async Task CompleteAsync(string key, string resultRef)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var claim = await db.MaxioWriteClaims.FirstOrDefaultAsync(c => c.ClaimKey == key);
        if (claim == null) return;
        claim.Status = MaxioWriteClaim.Done;
        claim.ResultRef = resultRef;
        await db.SaveChangesAsync();
    }

    /// <summary>Frees the key (the provider refused the write, or the claim was abandoned).</summary>
    public async Task ReleaseAsync(string key)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var claim = await db.MaxioWriteClaims.FirstOrDefaultAsync(c => c.ClaimKey == key);
        if (claim == null) return;
        db.MaxioWriteClaims.Remove(claim);
        try { await db.SaveChangesAsync(); }
        catch (DbUpdateConcurrencyException) { /* already released by another request */ }
    }

    public static bool IsAbandoned(MaxioWriteClaim claim) =>
        claim.Status == MaxioWriteClaim.InProgress && DateTime.UtcNow - claim.TakenAtUtc > AbandonedAfter;
}

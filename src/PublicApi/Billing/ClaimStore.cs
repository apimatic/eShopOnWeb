using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Claims taken before a billing write reaches Maxio. The second claimant for the same key is refused by the
/// primary key of <c>MaxioClaims</c>, before any call to Maxio is made.
/// </summary>
public class ClaimStore
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(5);
    private readonly IServiceScopeFactory _scopes;

    public ClaimStore(IServiceScopeFactory scopes)
    {
        _scopes = scopes;
    }

    public async Task<bool> TryClaimAsync(string key, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();

        var cutoff = DateTime.UtcNow - StaleAfter;
        var stale = await db.MaxioClaims.Where(c => c.Key == key && c.CreatedUtc < cutoff).ToListAsync(ct);
        if (stale.Count > 0)
        {
            db.MaxioClaims.RemoveRange(stale);
            try { await db.SaveChangesAsync(ct); } catch (DbUpdateException) { }
            db.ChangeTracker.Clear();
        }

        try
        {
            db.MaxioClaims.Add(new MaxioClaim { Key = key, CreatedUtc = DateTime.UtcNow });
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException || ex is InvalidOperationException)
        {
            return false;
        }
    }

    public async Task ReleaseAsync(string key)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var claim = await db.MaxioClaims.FirstOrDefaultAsync(c => c.Key == key);
        if (claim != null)
        {
            db.MaxioClaims.Remove(claim);
            await db.SaveChangesAsync();
        }
    }
}

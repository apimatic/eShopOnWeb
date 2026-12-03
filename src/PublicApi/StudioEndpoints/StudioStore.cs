using System.Linq;
using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The claim table of this app (AppIdentityDbContext.StudioClaims). Each call uses its own scope so that a
/// waiting request re-reads what another request wrote.
/// </summary>
public class StudioStore
{
    private readonly IServiceScopeFactory _scopes;

    public StudioStore(IServiceScopeFactory scopes) => _scopes = scopes;

    /// <summary>Inserts a Pending claim. False when the primary key already exists.</summary>
    public async Task<bool> TryInsertAsync(string kind, string key, string userName)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        try
        {
            db.StudioClaims.Add(new StudioClaim { Kind = kind, ClaimKey = key, UserName = userName });
            await db.SaveChangesAsync();
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            // Primary key refused (SQL Server: DbUpdateException; the in-memory store: ArgumentException / InvalidOperationException):
            // another request holds the claim. Anything else shows as a missing row to the caller, which gives up after a few tries.
            return false;
        }
    }

    public async Task<StudioClaim?> GetAsync(string kind, string key)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        return await db.StudioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Kind == kind && c.ClaimKey == key);
    }

    public async Task CompleteAsync(string kind, string key, long? bookingId, string json)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        var row = await db.StudioClaims.FirstOrDefaultAsync(c => c.Kind == kind && c.ClaimKey == key);
        if (row is null) return;
        row.State = StudioClaim.Done;
        row.MindbodyBookingId = bookingId;
        row.ResultJson = json;
        await db.SaveChangesAsync();
    }

    public async Task DeleteAsync(string kind, string key)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        var row = await db.StudioClaims.FirstOrDefaultAsync(c => c.Kind == kind && c.ClaimKey == key);
        if (row is null) return;
        db.StudioClaims.Remove(row);
        try { await db.SaveChangesAsync(); } catch (DbUpdateException) { /* already removed by another request */ }
    }

    /// <summary>Removes the booking claim that produced a booking, so the shopper may book that place again.</summary>
    public async Task DeleteByBookingIdAsync(string kind, long bookingId)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        var rows = await db.StudioClaims.Where(c => c.Kind == kind && c.MindbodyBookingId == bookingId).ToListAsync();
        if (rows.Count == 0) return;
        db.StudioClaims.RemoveRange(rows);
        try { await db.SaveChangesAsync(); } catch (DbUpdateException) { }
    }
}

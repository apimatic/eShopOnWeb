using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Claims and studio-client rows in the identity database. Each operation uses its own context so that
/// a refused insert (primary key) never leaves tracked state behind, and polling sees committed rows.
/// </summary>
public class StudioStore
{
    private readonly IServiceScopeFactory _scopes;

    public StudioStore(IServiceScopeFactory scopes) => _scopes = scopes;

    private async Task<T> With<T>(Func<AppIdentityDbContext, Task<T>> work)
    {
        using var scope = _scopes.CreateScope();
        return await work(scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>());
    }

    // ----- claims

    /// <summary>Inserts the claim. False when the store refuses it because the key already exists.</summary>
    public Task<bool> TryClaimAsync(StudioClaim claim) => With(async db =>
    {
        db.StudioClaims.Add(claim);
        try
        {
            await db.SaveChangesAsync();
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            db.ChangeTracker.Clear();
            if (await db.StudioClaims.AsNoTracking().AnyAsync(c => c.Key == claim.Key)) return false;
            throw;
        }
    });

    public Task<StudioClaim?> GetClaimAsync(string key) =>
        With(db => db.StudioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key));

    public Task<StudioClaim?> FindBookingAsync(string userName, string kind, string bookingId) =>
        With(db => db.StudioClaims.AsNoTracking().FirstOrDefaultAsync(c =>
            c.UserName == userName && c.Kind == kind && c.BookingId == bookingId
            && (c.State == StudioClaimStates.Done || c.State == StudioClaimStates.Cancelled)));

    public Task CompleteAsync(string key, string state, int statusCode, string? bookingId, string? resultJson) => With(async db =>
    {
        var claim = await db.StudioClaims.FirstOrDefaultAsync(c => c.Key == key);
        if (claim == null) return 0;
        claim.State = state;
        claim.StatusCode = statusCode;
        claim.BookingId = bookingId ?? claim.BookingId;
        claim.ResultJson = resultJson ?? claim.ResultJson;
        claim.UpdatedUtc = DateTime.UtcNow;
        return await db.SaveChangesAsync();
    });

    public Task SetStateAsync(string key, string state) => With(async db =>
    {
        var claim = await db.StudioClaims.FirstOrDefaultAsync(c => c.Key == key);
        if (claim == null) return 0;
        claim.State = state;
        claim.UpdatedUtc = DateTime.UtcNow;
        return await db.SaveChangesAsync();
    });

    public Task ReleaseClaimAsync(string key) => With(async db =>
    {
        var claim = await db.StudioClaims.FirstOrDefaultAsync(c => c.Key == key);
        if (claim == null) return 0;
        db.StudioClaims.Remove(claim);
        return await db.SaveChangesAsync();
    });

    /// <summary>1 + the number of that user's bookings with the key prefix that were cancelled.</summary>
    public Task<int> NextGenerationAsync(string prefix) =>
        With(async db => 1 + await db.StudioClaims.AsNoTracking()
            .CountAsync(c => c.Key.StartsWith(prefix) && c.State == StudioClaimStates.Cancelled));

    // ----- studio clients

    public Task<StudioClient?> GetClientAsync(string userName) =>
        With(db => db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserName == userName));

    public Task<bool> TryClaimClientAsync(StudioClient client) => With(async db =>
    {
        db.StudioClients.Add(client);
        try
        {
            await db.SaveChangesAsync();
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            db.ChangeTracker.Clear();
            if (await db.StudioClients.AsNoTracking().AnyAsync(c => c.UserName == client.UserName)) return false;
            throw;
        }
    });

    public Task MarkClientReadyAsync(string userName, string mindbodyClientId) => With(async db =>
    {
        var c = await db.StudioClients.FirstOrDefaultAsync(x => x.UserName == userName);
        if (c == null) return 0;
        c.State = StudioClientStates.Ready;
        c.MindbodyClientId = mindbodyClientId;
        return await db.SaveChangesAsync();
    });

    public Task ReleaseClientAsync(string userName) => With(async db =>
    {
        var c = await db.StudioClients.FirstOrDefaultAsync(x => x.UserName == userName);
        if (c == null) return 0;
        db.StudioClients.Remove(c);
        return await db.SaveChangesAsync();
    });
}

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Claims on studio writes, kept in the app's own database. A claim is an insert whose primary key
/// the store refuses a second time, so the second caller is stopped before it reaches the studio system.
/// </summary>
public sealed class StudioClaimStore
{
    private readonly CatalogContext _db;

    public StudioClaimStore(CatalogContext db)
    {
        _db = db;
    }

    // ---- operations (bookings and cancellations) ----

    public async Task<bool> TryClaimOperationAsync(string key, string clientId)
    {
        _db.StudioOperationClaims.Add(new StudioOperationClaim
        {
            Key = key,
            ClientId = clientId,
            State = StudioOperationClaim.Pending,
            ClaimedAtUtc = DateTime.UtcNow,
        });
        return await TrySaveClaimAsync();
    }

    public async Task<StudioOperationClaim?> GetOperationAsync(string key)
    {
        _db.ChangeTracker.Clear();
        return await _db.StudioOperationClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key);
    }

    public async Task SetOperationStateAsync(string key, string state, string? result = null)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioOperationClaims.FirstOrDefaultAsync(c => c.Key == key);
        if (row == null) return;
        row.State = state;
        if (result != null) row.Result = result;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
    }

    public async Task ReleaseOperationAsync(string key)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioOperationClaims.FirstOrDefaultAsync(c => c.Key == key);
        if (row == null) return;
        _db.StudioOperationClaims.Remove(row);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
    }

    // ---- client links ----

    public async Task<StudioClientLink?> GetLinkAsync(string userId)
    {
        _db.ChangeTracker.Clear();
        return await _db.StudioClientLinks.AsNoTracking().FirstOrDefaultAsync(l => l.UserId == userId);
    }

    public async Task<bool> TryClaimLinkAsync(string userId, string newId)
    {
        _db.StudioClientLinks.Add(new StudioClientLink
        {
            UserId = userId,
            NewId = newId,
            State = StudioClientLink.Pending,
            ClaimedAtUtc = DateTime.UtcNow,
        });
        return await TrySaveClaimAsync();
    }

    public async Task CompleteLinkAsync(string userId, string clientId)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioClientLinks.FirstOrDefaultAsync(l => l.UserId == userId);
        if (row == null) return;
        row.State = StudioClientLink.Linked;
        row.ClientId = clientId;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
    }

    public async Task ReleaseLinkAsync(string userId)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioClientLinks.FirstOrDefaultAsync(l => l.UserId == userId);
        if (row == null) return;
        _db.StudioClientLinks.Remove(row);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
    }

    private async Task<bool> TrySaveClaimAsync()
    {
        try
        {
            await _db.SaveChangesAsync();
            _db.ChangeTracker.Clear();
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            // The store refused the second claim on the same key.
            _db.ChangeTracker.Clear();
            return false;
        }
    }
}

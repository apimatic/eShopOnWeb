using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The app's own records of studio writes: which studio client belongs to which shopper, and a claim for
/// each booking or cancellation. A claim is an insert whose primary key a second claimant cannot take.
/// Every call uses a short scope of its own so one claim never shares tracked state with another.
/// </summary>
public sealed class StudioStore
{
    private readonly IServiceScopeFactory _scopes;

    public StudioStore(IServiceScopeFactory scopes) => _scopes = scopes;

    /// <summary>
    /// A second insert of the same primary key: a <see cref="DbUpdateException"/> on a real database, and the
    /// provider's own <see cref="ArgumentException"/> on the in-memory one.
    /// </summary>
    private static bool IsDuplicateKey(Exception ex) => ex is DbUpdateException or ArgumentException;

    // ----- client rows -----

    public async Task<StudioClient?> GetClientAsync(string username)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        return await db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.Username == username);
    }

    /// <summary>Takes the right to create this shopper's studio client. False when someone already has it.</summary>
    public async Task<bool> TryClaimClientAsync(string username)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        db.StudioClients.Add(new StudioClient { Username = username, Status = StudioClient.CREATING });
        try
        {
            await db.SaveChangesAsync();
            return true;
        }
        catch (Exception ex) when (IsDuplicateKey(ex))
        {
            return false;
        }
    }

    public async Task SetClientCreatedAsync(string username, string mindbodyClientId)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var row = await db.StudioClients.FirstAsync(c => c.Username == username);
        row.MindbodyClientId = mindbodyClientId;
        row.Status = StudioClient.CREATED;
        await db.SaveChangesAsync();
    }

    public async Task ReleaseClientAsync(string username)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var row = await db.StudioClients.FirstOrDefaultAsync(c => c.Username == username && c.Status == StudioClient.CREATING);
        if (row is null) return;
        db.StudioClients.Remove(row);
        await db.SaveChangesAsync();
    }

    // ----- claims -----

    /// <summary>Takes a claim. False when a claim with this key already exists.</summary>
    public async Task<bool> TryClaimAsync(string key)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        db.StudioClaims.Add(new StudioClaim { Key = key, State = StudioClaim.PENDING });
        try
        {
            await db.SaveChangesAsync();
            return true;
        }
        catch (Exception ex) when (IsDuplicateKey(ex))
        {
            return false;
        }
    }

    public async Task<StudioClaim?> GetClaimAsync(string key)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        return await db.StudioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key);
    }

    public async Task CompleteClaimAsync(string key, string? result)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var row = await db.StudioClaims.FirstAsync(c => c.Key == key);
        row.State = StudioClaim.DONE;
        row.Result = result;
        await db.SaveChangesAsync();
    }

    public async Task ReleaseClaimAsync(string key)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var row = await db.StudioClaims.FirstOrDefaultAsync(c => c.Key == key);
        if (row is null) return;
        db.StudioClaims.Remove(row);
        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            // already released by someone else
        }
    }

    /// <summary>Records a completed claim in one step (used for reference rows that nobody races for).</summary>
    public async Task SaveReferenceAsync(string key, string value)
    {
        await ReleaseClaimAsync(key);
        await TryClaimAsync(key);
        await CompleteClaimAsync(key, value);
    }
}

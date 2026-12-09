using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Claims on Maxio writes, kept in the app's own store. The claim is written BEFORE the SDK call;
/// the primary key refuses a second claim for the same key.
/// </summary>
public class ClaimStore
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(5);
    private readonly CatalogContext _db;

    public ClaimStore(CatalogContext db)
    {
        _db = db;
    }

    /// <summary>True when the claim was made; false when somebody else already holds it.</summary>
    public async Task<bool> TryClaimAsync(string key, string? value, CancellationToken ct)
    {
        try
        {
            _db.MaxioWriteClaims.Add(new MaxioWriteClaim { Key = key, Value = value, CreatedAt = DateTimeOffset.UtcNow });
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            // the key is already held (SQL Server: DbUpdateException; the in-memory provider: InvalidOperationException/ArgumentException)
            _db.ChangeTracker.Clear();
            return false;
        }
    }

    /// <summary>Claim a transient key; a claim older than five minutes is taken over so a crash cannot wedge it.</summary>
    public async Task<bool> TryClaimTransientAsync(string key, CancellationToken ct)
    {
        if (await TryClaimAsync(key, null, ct)) return true;
        var existing = await _db.MaxioWriteClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
        if (existing is null) return await TryClaimAsync(key, null, ct);
        if (DateTimeOffset.UtcNow - existing.CreatedAt < StaleAfter) return false;
        await ReleaseAsync(key, CancellationToken.None);
        return await TryClaimAsync(key, null, ct);
    }

    public async Task<string?> GetValueAsync(string key, CancellationToken ct) =>
        (await _db.MaxioWriteClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct))?.Value;

    public async Task SetValueAsync(string key, string value, CancellationToken ct)
    {
        var row = await _db.MaxioWriteClaims.FirstOrDefaultAsync(c => c.Key == key, ct);
        if (row is null) return;
        row.Value = value;
        await _db.SaveChangesAsync(ct);
    }

    public async Task ReleaseAsync(string key, CancellationToken ct)
    {
        var row = await _db.MaxioWriteClaims.FirstOrDefaultAsync(c => c.Key == key, ct);
        if (row is null) return;
        _db.MaxioWriteClaims.Remove(row);
        await _db.SaveChangesAsync(ct);
    }
}

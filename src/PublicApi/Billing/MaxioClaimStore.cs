using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Insert-or-fail claims in the app's own catalog store (primary key = claim key).
/// Flow for every write: TryClaim -> SDK call -> Complete (or Release when refused).
/// </summary>
public class MaxioClaimStore
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(2);
    private readonly CatalogContext _db;

    public MaxioClaimStore(CatalogContext db)
    {
        _db = db;
    }

    public async Task<bool> TryClaimAsync(string key, CancellationToken ct)
    {
        // A claim that never completed (crashed instance) must not refuse requests forever.
        var existing = await _db.MaxioWriteClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
        if (existing is not null && existing.Result is null && DateTime.UtcNow - existing.CreatedAtUtc > StaleAfter)
            await ReleaseAsync(key, ct);

        var claim = new MaxioWriteClaim { Key = key };
        _db.MaxioWriteClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException or InvalidOperationException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            return false;
        }
    }

    public async Task CompleteAsync(string key, string result, CancellationToken ct)
    {
        var claim = await _db.MaxioWriteClaims.FirstOrDefaultAsync(c => c.Key == key, ct);
        if (claim is null) return;
        claim.Result = result;
        await _db.SaveChangesAsync(ct);
    }

    public async Task ReleaseAsync(string key, CancellationToken ct = default)
    {
        var claim = await _db.MaxioWriteClaims.FirstOrDefaultAsync(c => c.Key == key, ct);
        if (claim is null) return;
        _db.MaxioWriteClaims.Remove(claim);
        try { await _db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { /* already released by someone else */ }
        _db.Entry(claim).State = EntityState.Detached;
    }

    /// <summary>
    /// Waits (within the caller's token) for the first request's recorded result.
    /// Returns null when the claim was released instead (the first request was refused): the caller proceeds itself.
    /// </summary>
    public async Task<string?> AwaitResultAsync(string key, CancellationToken ct)
    {
        while (true)
        {
            var row = await _db.MaxioWriteClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
            if (row is null) return null;
            if (row.Result is not null) return row.Result;
            if (DateTime.UtcNow - row.CreatedAtUtc > StaleAfter) return null;
            await Task.Delay(150, ct);
        }
    }
}

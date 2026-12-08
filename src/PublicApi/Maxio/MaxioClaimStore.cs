using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Claims taken before a Maxio write, kept in the app's own store (<see cref="CatalogContext"/>). The key is the
/// primary key, so the store refuses the second claim for the same operation.
/// </summary>
public class MaxioClaimStore
{
    private readonly CatalogContext _db;

    public MaxioClaimStore(CatalogContext db) => _db = db;

    /// <summary>A claim still "in progress" after this long belongs to a request that died.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Inserts the claim. False when the store already holds it (a second caller). A claim left as "unknown" (a write
    /// whose outcome could not be settled) or abandoned in progress is released first, so one failure cannot refuse
    /// every later attempt; callers re-read Maxio before they write again.
    /// </summary>
    public async Task<bool> TryClaim(string key, CancellationToken ct)
    {
        if (await Insert(key, ct)) return true;

        var existing = await _db.MaxioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
        if (existing is null) return await Insert(key, ct);
        var abandoned = existing.Status == "Unknown" ||
                        (existing.Status == "InProgress" && DateTime.UtcNow - existing.CreatedUtc > StaleAfter);
        if (!abandoned) return false;
        try
        {
            var tracked = await _db.MaxioClaims.FindAsync(new object[] { key }, ct);
            if (tracked is not null)
            {
                _db.MaxioClaims.Remove(tracked);
                await _db.SaveChangesAsync(ct);
            }
        }
        catch (DbUpdateConcurrencyException)
        {
            // another caller took the abandoned claim over first; the insert below decides who wins
        }
        return await Insert(key, ct);
    }

    private async Task<bool> Insert(string key, CancellationToken ct)
    {
        var claim = new MaxioClaim { Key = key };
        _db.MaxioClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            return false;
        }
    }

    public async Task Complete(string key, string? maxioId, CancellationToken ct)
    {
        var claim = await _db.MaxioClaims.FindAsync(new object[] { key }, ct);
        if (claim is null) return;
        claim.Status = "Done";
        claim.MaxioId = maxioId;
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>Marks the claim as "outcome unknown" so it stays and a retry re-reads Maxio before writing again.</summary>
    public async Task MarkUnknown(string key, CancellationToken ct)
    {
        var claim = await _db.MaxioClaims.FindAsync(new object[] { key }, ct);
        if (claim is null) return;
        claim.Status = "Unknown";
        await _db.SaveChangesAsync(ct);
    }

    public async Task<MaxioClaim?> Get(string key, CancellationToken ct) =>
        await _db.MaxioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);

    public async Task Release(string key, CancellationToken ct)
    {
        var claim = await _db.MaxioClaims.FindAsync(new object[] { key }, ct);
        if (claim is null) return;
        _db.MaxioClaims.Remove(claim);
        await _db.SaveChangesAsync(ct);
    }
}

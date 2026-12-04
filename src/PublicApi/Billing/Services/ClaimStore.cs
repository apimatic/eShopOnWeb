using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Billing.Services;

/// <summary>
/// Claim, then SDK call, then release. The claim is a primary-key insert in the app's own store, taken before
/// the call to Maxio, so a concurrent second caller is refused before it reaches the billing system.
/// </summary>
public class ClaimStore
{
    private static readonly TimeSpan Expiry = TimeSpan.FromMinutes(2);
    private readonly CatalogContext _db;

    public ClaimStore(CatalogContext db) => _db = db;

    /// <summary>Takes the claim; throws 409 when another request already holds it.</summary>
    public async Task<IAsyncDisposable> ClaimAsync(string key, CancellationToken ct)
    {
        if (!await TryClaimAsync(key, ct))
            throw new BillingException(409, "Another request for the same billing change is already in progress; try again shortly.");
        return new Release(this, key);
    }

    public async Task<bool> TryClaimAsync(string key, CancellationToken ct)
    {
        var cutoff = DateTime.UtcNow - Expiry;
        var stale = await _db.MaxioWriteClaims.Where(c => c.ClaimKey == key && c.ClaimedAtUtc < cutoff).ToListAsync(ct);
        if (stale.Count > 0)
        {
            _db.MaxioWriteClaims.RemoveRange(stale);
            try { await _db.SaveChangesAsync(ct); } catch (DbUpdateException) { _db.ChangeTracker.Clear(); }
        }

        _db.MaxioWriteClaims.Add(new MaxioWriteClaim { ClaimKey = key, ClaimedAtUtc = DateTime.UtcNow });
        try
        {
            await _db.SaveChangesAsync(ct);
            _db.ChangeTracker.Clear();
            return true;
        }
        catch (Exception e) when (e is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            // The primary key refused the second claim.
            _db.ChangeTracker.Clear();
            return false;
        }
    }

    private async Task ReleaseAsync(string key)
    {
        try
        {
            _db.ChangeTracker.Clear();
            var existing = await _db.MaxioWriteClaims.FirstOrDefaultAsync(c => c.ClaimKey == key);
            if (existing != null)
            {
                _db.MaxioWriteClaims.Remove(existing);
                await _db.SaveChangesAsync();
            }
        }
        catch (Exception)
        {
            // an unreleased claim expires on its own
            _db.ChangeTracker.Clear();
        }
    }

    private sealed class Release : IAsyncDisposable
    {
        private readonly ClaimStore _store;
        private readonly string _key;
        public Release(ClaimStore store, string key) { _store = store; _key = key; }
        public ValueTask DisposeAsync() => new(_store.ReleaseAsync(_key));
    }
}

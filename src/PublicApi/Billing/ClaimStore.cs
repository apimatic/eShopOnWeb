using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Claims before a billing write: the store's primary key refuses a second concurrent claim.</summary>
public class ClaimStore
{
    private readonly CatalogContext _db;
    public ClaimStore(CatalogContext db) => _db = db;

    /// <summary>Takes the claim (409 if held) and returns a handle that releases it.</summary>
    public async Task<IAsyncDisposable> ClaimAsync(string key, CancellationToken ct)
    {
        // an abandoned claim (process died mid-call) expires after 10 minutes
        var stale = DateTimeOffset.UtcNow.AddMinutes(-10);
        var old = await _db.BillingClaims.Where(c => c.Key == key && c.ClaimedAt < stale).ToListAsync(ct);
        if (old.Count > 0)
        {
            _db.BillingClaims.RemoveRange(old);
            try { await _db.SaveChangesAsync(ct); } catch (DbUpdateException) { _db.ChangeTracker.Clear(); }
        }

        _db.BillingClaims.Add(new BillingClaim { Key = key, ClaimedAt = DateTimeOffset.UtcNow });
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            _db.ChangeTracker.Clear();
            throw new BillingException(409, "The same request is already in progress.");
        }
        return new Release(_db, key);
    }

    private sealed class Release : IAsyncDisposable
    {
        private readonly CatalogContext _db;
        private readonly string _key;
        public Release(CatalogContext db, string key) { _db = db; _key = key; }

        public async ValueTask DisposeAsync()
        {
            _db.ChangeTracker.Clear();
            var row = await _db.BillingClaims.FirstOrDefaultAsync(c => c.Key == _key);
            if (row is not null)
            {
                _db.BillingClaims.Remove(row);
                await _db.SaveChangesAsync();
            }
        }
    }
}

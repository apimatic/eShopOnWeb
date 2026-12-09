using System;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Claims taken before a write to Maxio. The claim is a row whose primary key is the claim key:
/// the store refuses a second claim for the same operation, so the second caller is stopped before
/// it reaches Maxio. A claim is released once the call has finished, and a stale one (a process
/// that died mid-call) expires after <see cref="Ttl"/>.
/// </summary>
public class MaxioClaims
{
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(2);
    private readonly CatalogContext _db;

    public MaxioClaims(CatalogContext db)
    {
        _db = db;
    }

    /// <summary>Takes the claim, or throws a 409 when someone else holds it.</summary>
    public async Task<Claim> Take(string key)
    {
        key = key.Length > 300 ? key[..300] : key;
        var claim = await TryTake(key);
        if (claim == null)
            throw BillingException.Conflict("The same request is already in progress. Try again in a moment.");
        return claim;
    }

    public async Task<Claim?> TryTake(string key)
    {
        key = key.Length > 300 ? key[..300] : key;
        try
        {
            var stale = await _db.MaxioWriteClaims.FirstOrDefaultAsync(c => c.Key == key);
            if (stale != null)
            {
                if (DateTimeOffset.UtcNow - stale.ClaimedAt < Ttl)
                    return null;
                _db.MaxioWriteClaims.Remove(stale);
                await _db.SaveChangesAsync();
            }

            var row = new MaxioWriteClaim { Key = key, ClaimedAt = DateTimeOffset.UtcNow };
            _db.MaxioWriteClaims.Add(row);
            await _db.SaveChangesAsync(); // the primary key refuses the second claim
            return new Claim(_db, row);
        }
        catch (DbUpdateException)
        {
            _db.ChangeTracker.Clear();
            return null;
        }
    }

    public sealed class Claim : IAsyncDisposable
    {
        private readonly CatalogContext _db;
        private readonly MaxioWriteClaim _row;

        internal Claim(CatalogContext db, MaxioWriteClaim row)
        {
            _db = db;
            _row = row;
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                _db.MaxioWriteClaims.Remove(_row);
                await _db.SaveChangesAsync();
            }
            catch (DbUpdateException)
            {
                // already gone (expired and re-taken); nothing to release
                _db.ChangeTracker.Clear();
            }
        }
    }
}

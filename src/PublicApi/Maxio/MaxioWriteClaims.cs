using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Claim -> SDK call -> release. The claim is a row whose primary key is refused by the store for a
/// second caller, so the second caller is stopped before it reaches Maxio.
/// </summary>
public class MaxioWriteClaims
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(2); // longer than the 60 s call budget

    private readonly CatalogContext _db;

    public MaxioWriteClaims(CatalogContext db)
    {
        _db = db;
    }

    public async Task<IAsyncDisposable> ClaimAsync(string key, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var claim = new MaxioWriteClaim { Key = key, CreatedAtUtc = DateTime.UtcNow };
            try
            {
                _db.MaxioWriteClaims.Add(claim);
                await _db.SaveChangesAsync(ct);
                return new Release(_db, claim);
            }
            catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
            {
                _db.Entry(claim).State = EntityState.Detached;
                // A claim left behind by a crashed or timed-out call expires; clear it once and retry.
                var existing = await _db.MaxioWriteClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
                if (existing != null && attempt == 0 && DateTime.UtcNow - existing.CreatedAtUtc > StaleAfter)
                {
                    await TryDeleteAsync(key);
                    continue;
                }
                throw new BillingException(409, "Another billing request for this item is already in progress. Try again shortly.", ex);
            }
        }
        throw new BillingException(409, "Another billing request for this item is already in progress. Try again shortly.");
    }

    private async Task TryDeleteAsync(string key)
    {
        try
        {
            var stub = new MaxioWriteClaim { Key = key };
            _db.Attach(stub);
            _db.Remove(stub);
            await _db.SaveChangesAsync();
        }
        catch (Exception)
        {
            // someone else released it first; the next insert decides
        }
        finally
        {
            foreach (var e in _db.ChangeTracker.Entries<MaxioWriteClaim>()) e.State = EntityState.Detached;
        }
    }

    private sealed class Release : IAsyncDisposable
    {
        private readonly CatalogContext _db;
        private readonly MaxioWriteClaim _claim;

        public Release(CatalogContext db, MaxioWriteClaim claim)
        {
            _db = db;
            _claim = claim;
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                _db.MaxioWriteClaims.Remove(_claim);
                await _db.SaveChangesAsync();
            }
            catch (Exception)
            {
                _db.Entry(_claim).State = EntityState.Detached; // expires via StaleAfter
            }
        }
    }
}

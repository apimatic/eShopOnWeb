using System;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Claim taken (insert on a primary key) before a Maxio write; a second concurrent caller is refused with 409.
/// The claim is released once the write has settled.
/// </summary>
public class ClaimStore
{
    private readonly CatalogContext _db;

    public ClaimStore(CatalogContext db)
    {
        _db = db;
    }

    public async Task<IAsyncDisposable> ClaimAsync(string key, bool retry = true)
    {
        _db.BillingClaims.Add(new BillingClaim { Key = key, CreatedAtUtc = DateTime.UtcNow });
        try
        {
            await _db.SaveChangesAsync();
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            // the primary key refused the second claim (SQL: DbUpdateException; in-memory: ArgumentException/InvalidOperationException)
            _db.ChangeTracker.Clear();
            // a claim whose holder died is never released: expire it so one crash is not a permanent refusal
            var stale = await _db.BillingClaims.FirstOrDefaultAsync(c => c.Key == key && c.CreatedAtUtc < DateTime.UtcNow.AddMinutes(-2));
            if (stale != null && retry)
            {
                _db.BillingClaims.Remove(stale);
                try { await _db.SaveChangesAsync(); } catch (Exception) { _db.ChangeTracker.Clear(); }
                return await ClaimAsync(key, retry: false);
            }
            throw new BillingException(409, "The same request is already being processed. Try again shortly.", ex);
        }

        return new Claim(_db, key);
    }

    private sealed class Claim : IAsyncDisposable
    {
        private readonly CatalogContext _db;
        private readonly string _key;

        public Claim(CatalogContext db, string key)
        {
            _db = db;
            _key = key;
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                var claim = await _db.BillingClaims.FindAsync(_key);
                if (claim != null)
                {
                    _db.BillingClaims.Remove(claim);
                    await _db.SaveChangesAsync();
                }
            }
            catch (Exception)
            {
                _db.ChangeTracker.Clear();
            }
        }
    }
}

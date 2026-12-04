using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Claims on billing writes, kept in the app's own store (<see cref="CatalogContext"/>). The claim row's primary
/// key makes the store refuse a second concurrent claim; claim -> SDK call -> release.
/// </summary>
public class ClaimStore
{
    private static readonly TimeSpan Expiry = TimeSpan.FromMinutes(10);
    private readonly CatalogContext _db;

    public ClaimStore(CatalogContext db)
    {
        _db = db;
    }

    /// <summary>Takes the claim or throws a 409. Dispose the result to release it.</summary>
    public async Task<IAsyncDisposable> ClaimAsync(string key, string what, CancellationToken ct)
    {
        key = key.Length > 300 ? key[..300] : key;

        // A crashed process must not wedge a key forever: drop claims older than the expiry.
        var cutoff = DateTime.UtcNow - Expiry;
        var stale = await _db.BillingClaims.Where(c => c.CreatedAtUtc < cutoff).ToListAsync(ct);
        if (stale.Count > 0)
        {
            _db.BillingClaims.RemoveRange(stale);
            try { await _db.SaveChangesAsync(ct); }
            catch (DbUpdateException) { _db.ChangeTracker.Clear(); }
        }

        var claim = new BillingClaim { Key = key, CreatedAtUtc = DateTime.UtcNow };
        _db.BillingClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            // The store refused the second claim on the same primary key.
            _db.Entry(claim).State = EntityState.Detached;
            throw BillingException.Conflict($"{what} is already in progress.");
        }
        return new Release(_db, claim);
    }

    private sealed class Release : IAsyncDisposable
    {
        private readonly CatalogContext _db;
        private readonly BillingClaim _claim;

        public Release(CatalogContext db, BillingClaim claim)
        {
            _db = db;
            _claim = claim;
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                _db.BillingClaims.Remove(_claim);
                await _db.SaveChangesAsync(CancellationToken.None);
            }
            catch (Exception)
            {
                _db.ChangeTracker.Clear(); // expiry sweeps a claim we could not release
            }
        }
    }
}

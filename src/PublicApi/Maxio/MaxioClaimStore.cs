using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Claim -> SDK call -> record result. The claim is a row of its own, inserted before the Maxio call;
/// the primary key (Operation, Key) makes the store refuse a second caller.
/// </summary>
public class MaxioClaimStore
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(MaxioServiceCollectionExtensions.CallBudget.TotalSeconds * 2);
    private readonly CatalogContext _db;

    public MaxioClaimStore(CatalogContext db)
    {
        _db = db;
    }

    /// <summary>Takes the claim, runs <paramref name="work"/>, and releases the claim. A second claimant gets 409.</summary>
    public async Task<T> RunClaimedAsync<T>(string operation, string key, Func<Task<T>> work)
    {
        await ClaimAsync(operation, key);
        try
        {
            return await work();
        }
        finally
        {
            await ReleaseAsync(operation, key);
        }
    }

    private async Task ClaimAsync(string operation, string key)
    {
        // Claims whose holder died before releasing are purged so one crash does not refuse a write forever.
        var cutoff = DateTime.UtcNow - StaleAfter;
        var stale = await _db.MaxioWriteClaims.Where(c => c.CreatedAtUtc < cutoff).ToListAsync();
        if (stale.Count > 0)
        {
            _db.MaxioWriteClaims.RemoveRange(stale);
            try { await _db.SaveChangesAsync(); }
            catch (DbUpdateException) { _db.ChangeTracker.Clear(); }
        }

        var claim = new MaxioWriteClaim { Operation = operation, Key = key, CreatedAtUtc = DateTime.UtcNow };
        _db.MaxioWriteClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync();
        }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException or InvalidOperationException)
        {
            // The store refused the second claim: a primary-key violation (SQL Server raises DbUpdateException,
            // the in-memory store an ArgumentException for the duplicate key).
            _db.Entry(claim).State = EntityState.Detached;
            throw new MaxioException(409, "The same request is already being processed. Try again shortly.", ex);
        }
    }

    private async Task ReleaseAsync(string operation, string key)
    {
        try
        {
            _db.ChangeTracker.Clear();
            var claim = await _db.MaxioWriteClaims.FindAsync(operation, key);
            if (claim != null)
            {
                _db.MaxioWriteClaims.Remove(claim);
                await _db.SaveChangesAsync();
            }
        }
        catch (DbUpdateException)
        {
            // Purged as stale by someone else; nothing left to release.
        }
    }
}

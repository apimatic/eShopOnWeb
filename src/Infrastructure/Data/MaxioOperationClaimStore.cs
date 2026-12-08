using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Data;

public class MaxioOperationClaimStore : IMaxioOperationClaimStore
{
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);
    private readonly CatalogContext _db;

    public MaxioOperationClaimStore(CatalogContext db)
    {
        _db = db;
    }

    public async Task<bool> TryClaimAsync(string key, CancellationToken cancellationToken)
    {
        var cutoff = DateTime.UtcNow - Lease;
        var stale = await _db.Set<MaxioOperationClaim>()
            .Where(c => c.Key == key && c.ClaimedAtUtc < cutoff)
            .ToListAsync(cancellationToken);
        if (stale.Count > 0)
        {
            _db.RemoveRange(stale);
            try { await _db.SaveChangesAsync(cancellationToken); }
            catch (DbUpdateException) { _db.ChangeTracker.Clear(); }
        }

        _db.Add(new MaxioOperationClaim { Key = key, ClaimedAtUtc = DateTime.UtcNow });
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            // The primary key refused the second claim.
            _db.ChangeTracker.Clear();
            return false;
        }
    }

    public async Task ReleaseAsync(string key, CancellationToken cancellationToken)
    {
        _db.ChangeTracker.Clear();
        var rows = await _db.Set<MaxioOperationClaim>().Where(c => c.Key == key).ToListAsync(cancellationToken);
        if (rows.Count == 0) return;
        _db.RemoveRange(rows);
        await _db.SaveChangesAsync(cancellationToken);
    }
}

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Durable claims kept in the catalog database. The primary key refuses the second claim.
/// Order for every write: claim, SDK call, release.
/// </summary>
public class ClaimStore
{
    // endpoint budget (60 s) + 5 minutes: a claim older than this belongs to a crashed process
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(6);
    private readonly CatalogContext _db;

    public ClaimStore(CatalogContext db) => _db = db;

    /// <summary>Takes the claim or throws a 409 BillingException when somebody else holds it.</summary>
    public async Task ClaimAsync(string key, string what, CancellationToken ct)
    {
        await SweepStaleAsync(key, ct);
        _db.MaxioClaims.Add(new MaxioClaim { ClaimKey = key, CreatedAtUtc = DateTime.UtcNow });
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            _db.ChangeTracker.Clear();
            throw BillingException.Conflict($"{what} is already in progress.");
        }
    }

    public async Task ReleaseAsync(string key)
    {
        _db.ChangeTracker.Clear();
        var claim = await _db.MaxioClaims.FirstOrDefaultAsync(c => c.ClaimKey == key);
        if (claim != null)
        {
            _db.MaxioClaims.Remove(claim);
            await _db.SaveChangesAsync();
        }
    }

    private async Task SweepStaleAsync(string key, CancellationToken ct)
    {
        var cutoff = DateTime.UtcNow - StaleAfter;
        var stale = await _db.MaxioClaims.Where(c => c.ClaimKey == key && c.CreatedAtUtc < cutoff).ToListAsync(ct);
        if (stale.Count > 0)
        {
            _db.MaxioClaims.RemoveRange(stale);
            await _db.SaveChangesAsync(ct);
        }
    }
}

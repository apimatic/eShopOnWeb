using System.Linq;
using System;
using System.Net;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Claims taken before a Maxio write. The primary key on MaxioClaim.Key refuses a second caller.
/// </summary>
public class ClaimStore
{
    private readonly CatalogContext _db;

    public ClaimStore(CatalogContext db)
    {
        _db = db;
    }

    /// <summary>Takes the claim or throws a 409 when someone else holds it.</summary>
    public async Task<ClaimHandle> TakeAsync(string key)
    {
        var claim = new MaxioClaim { Key = key, CreatedUtc = DateTime.UtcNow };
        try
        {
            _db.MaxioClaims.Add(claim);
            await _db.SaveChangesAsync();
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            throw new BillingException(HttpStatusCode.Conflict, "The same operation is already in progress.", ex);
        }
        return new ClaimHandle(this, claim);
    }

    internal async Task ReleaseAsync(MaxioClaim claim)
    {
        try
        {
            var entry = _db.Entry(claim);
            if (entry.State == EntityState.Detached)
                _db.MaxioClaims.Attach(claim);
            _db.MaxioClaims.Remove(claim);
            await _db.SaveChangesAsync();
        }
        catch (Exception)
        {
            // a stale claim is cleared by SweepAsync
        }
    }

    /// <summary>Removes claims that were never released (e.g. process died mid-call).</summary>
    public async Task SweepAsync(TimeSpan olderThan)
    {
        var cutoff = DateTime.UtcNow - olderThan;
        var stale = await _db.MaxioClaims.Where(c => c.CreatedUtc < cutoff).ToListAsync();
        if (stale.Count > 0)
        {
            _db.MaxioClaims.RemoveRange(stale);
            await _db.SaveChangesAsync();
        }
    }
}

public sealed class ClaimHandle : IAsyncDisposable
{
    private readonly ClaimStore _store;
    private readonly MaxioClaim _claim;

    internal ClaimHandle(ClaimStore store, MaxioClaim claim)
    {
        _store = store;
        _claim = claim;
    }

    public ValueTask DisposeAsync() => new(_store.ReleaseAsync(_claim));
}

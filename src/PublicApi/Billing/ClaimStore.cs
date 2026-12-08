using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Claims on Maxio writes, kept in the catalog database. The string primary key refuses a second concurrent
/// claim (SQL Server and the InMemory provider alike).
/// </summary>
public class ClaimStore
{
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);
    private readonly CatalogContext _db;

    public ClaimStore(CatalogContext db)
    {
        _db = db;
    }

    /// <summary>Takes the claim or throws 409. A claim whose lease expired (crashed holder) is taken over.</summary>
    public async Task ClaimAsync(string key, string conflictMessage, CancellationToken ct)
    {
        var claim = new MaxioClaim { Key = key, State = ClaimStates.InFlight, CreatedUtc = DateTime.UtcNow };
        _db.MaxioClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
            return;
        }
        catch (Exception ex) when (ex is DbUpdateException || ex is InvalidOperationException)
        {
            // the second claim was refused by the store's primary key
            _db.Entry(claim).State = EntityState.Detached;
        }

        var existing = await _db.MaxioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
        if (existing != null && existing.State != ClaimStates.Done && DateTime.UtcNow - existing.CreatedUtc > Lease)
        {
            await RemoveAsync(key, ct);
            await ClaimOnceMoreAsync(key, conflictMessage, ct);
            return;
        }
        throw new BillingException(409, conflictMessage);
    }

    private async Task ClaimOnceMoreAsync(string key, string conflictMessage, CancellationToken ct)
    {
        var claim = new MaxioClaim { Key = key, State = ClaimStates.InFlight, CreatedUtc = DateTime.UtcNow };
        _db.MaxioClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is DbUpdateException || ex is InvalidOperationException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            throw new BillingException(409, conflictMessage);
        }
    }

    private async Task RemoveAsync(string key, CancellationToken ct)
    {
        var row = await _db.MaxioClaims.FirstOrDefaultAsync(c => c.Key == key, ct);
        if (row == null) return;
        _db.MaxioClaims.Remove(row);
        try { await _db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { _db.Entry(row).State = EntityState.Detached; }
    }

    /// <summary>Releases a claim (the provider refused the call, or the operation completed).</summary>
    public Task ReleaseAsync(string key) => RemoveAsync(key, CancellationToken.None);

    /// <summary>Keeps the claim with a final state (Done: never repeat; Unknown: outcome not settled).</summary>
    public async Task SetStateAsync(string key, string state, string? result = null)
    {
        var row = await _db.MaxioClaims.FirstOrDefaultAsync(c => c.Key == key);
        if (row == null) return;
        row.State = state;
        row.Result = result;
        row.CreatedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync();
    }
}

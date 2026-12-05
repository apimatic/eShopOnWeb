using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Claims and records on <see cref="StudioContext"/>. A claim is an insert whose primary key the store
/// refuses a second time; it is made before the Mindbody call it guards.
/// </summary>
public class StudioStore
{
    private readonly StudioContext _db;
    private readonly TimeProvider _time;

    public StudioStore(StudioContext db, TimeProvider time)
    {
        _db = db;
        _time = time;
    }

    public Task<StudioRecord?> FindAsync(string key, CancellationToken ct)
        => _db.Records.AsNoTracking().FirstOrDefaultAsync(r => r.Key == key, ct);

    public Task<StudioRecord?> FindByMindbodyIdAsync(string kind, string mindbodyId, string ownerKey, CancellationToken ct)
        => _db.Records.AsNoTracking().FirstOrDefaultAsync(
            r => r.Kind == kind && r.MindbodyId == mindbodyId && r.OwnerKey == ownerKey, ct);

    /// <summary>Makes the claim. False when the store refused it because the key is already there.</summary>
    public async Task<bool> TryClaimAsync(string key, string kind, string ownerKey, string? data, CancellationToken ct)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        _db.Records.Add(new StudioRecord
        {
            Key = key,
            Kind = kind,
            OwnerKey = ownerKey,
            State = StudioStates.Claimed,
            Data = data,
            CreatedUtc = now,
            UpdatedUtc = now,
        });
        try
        {
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
        {
            // SQL Server refuses the duplicate key with a DbUpdateException, the in-memory store with an ArgumentException
            _db.ChangeTracker.Clear();
            return false;
        }
    }

    public async Task SetAsync(string key, string state, string? mindbodyId, string? clientId, string? data, CancellationToken ct)
    {
        var record = await _db.Records.FirstOrDefaultAsync(r => r.Key == key, ct);
        if (record is null) return;
        record.State = state;
        if (mindbodyId != null) record.MindbodyId = mindbodyId;
        if (clientId != null) record.ClientId = clientId;
        if (data != null) record.Data = data;
        record.UpdatedUtc = _time.GetUtcNow().UtcDateTime;
        await _db.SaveChangesAsync(ct);
        _db.ChangeTracker.Clear();
    }

    /// <summary>Releases a claim after Mindbody refused the call (or it provably did not land).</summary>
    public async Task ReleaseAsync(string key, CancellationToken ct)
    {
        var record = await _db.Records.FirstOrDefaultAsync(r => r.Key == key, ct);
        if (record is null) return;
        _db.Records.Remove(record);
        await _db.SaveChangesAsync(ct);
        _db.ChangeTracker.Clear();
    }

    /// <summary>Waits for another request's claim to leave Claimed.</summary>
    public async Task<StudioRecord?> WaitSettledAsync(string key, TimeSpan staleAfter, CancellationToken ct)
    {
        while (true)
        {
            var record = await FindAsync(key, ct);
            if (record is null || record.State != StudioStates.Claimed) return record;
            if (_time.GetUtcNow().UtcDateTime - record.UpdatedUtc > staleAfter) return record;
            await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
        }
    }
}

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public enum ClaimResult
{
    /// <summary>This caller owns the claim and must make the Mindbody call.</summary>
    Acquired,
    /// <summary>This caller owns a claim whose earlier attempt may have reached Mindbody: reconcile before writing.</summary>
    AcquiredNeedsReconcile,
    /// <summary>An earlier caller's claim stands (see <see cref="StudioClaims.Existing"/>).</summary>
    Existing,
}

/// <summary>
/// The app's own record of studio writes. A claim is inserted BEFORE the Mindbody call; the primary key refuses
/// the second caller, so a retried or concurrent request never reaches Mindbody twice.
/// </summary>
public class StudioClaims
{
    public static readonly TimeSpan PendingStaleAfter = TimeSpan.FromSeconds(90);

    private readonly CatalogContext _db;
    private readonly TimeProvider _time;

    public StudioClaims(CatalogContext db, TimeProvider? time = null)
    {
        _db = db;
        _time = time ?? TimeProvider.System;
    }

    public StudioClaim? Existing { get; private set; }
    public StudioClaim? Current { get; private set; }

    public static string ClientKey(string owner) => $"client:{Norm(owner)}";
    public static string ClassKey(string owner, int classId) => $"class:{Norm(owner)}:{classId}";
    public static string AppointmentKey(string owner, int sessionTypeId, long staffId, DateTimeOffset start) =>
        $"appointment:{Norm(owner)}:{sessionTypeId}|{staffId}|{start.UtcDateTime:yyyyMMddTHHmmssZ}";
    private static string Norm(string s) => s.Trim().ToLowerInvariant();

    public Task<StudioClaim?> FindAsync(string key, CancellationToken ct) =>
        _db.StudioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);

    public Task<StudioClaim?> FindByMindbodyIdAsync(string kind, string mindbodyId, CancellationToken ct) =>
        _db.StudioClaims.FirstOrDefaultAsync(c => c.Kind == kind && c.MindbodyId == mindbodyId, ct);

    /// <summary>Insert-or-fail claim on <paramref name="key"/>.</summary>
    public async Task<ClaimResult> TryBeginAsync(string key, string kind, string owner, CancellationToken ct, int depth = 0)
    {
        var claim = new StudioClaim { Key = key, Kind = kind, Owner = owner, State = StudioClaim.StatePending, UpdatedUtc = _time.GetUtcNow().UtcDateTime };
        foreach (var stale in _db.ChangeTracker.Entries<StudioClaim>().Where(e => e.Entity.Key == key).ToList())
            stale.State = EntityState.Detached;
        try
        {
            _db.StudioClaims.Add(claim);
            await _db.SaveChangesAsync(ct);
            Current = claim;
            return ClaimResult.Acquired;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            // The primary key refused the insert (the in-memory store reports it as InvalidOperationException/ArgumentException).
            _db.Entry(claim).State = EntityState.Detached;
        }

        // The key is taken. Read the earlier claim and decide.
        for (var i = 0; i < 3; i++)
        {
            var existing = await _db.StudioClaims.FirstOrDefaultAsync(c => c.Key == key, ct);
            if (existing is null) // released in between: claim again
            {
                if (depth >= 3) throw new StudioException(503, "claim_unavailable", "The booking record could not be written, try again.");
                return await TryBeginAsync(key, kind, owner, ct, depth + 1);
            }
            await _db.Entry(existing).ReloadAsync(ct);
            Existing = existing;

            var stalePending = existing.State == StudioClaim.StatePending &&
                               _time.GetUtcNow().UtcDateTime - existing.UpdatedUtc > PendingStaleAfter;
            if (existing.State == StudioClaim.StateCancelled || stalePending)
            {
                var reconcile = stalePending;
                existing.State = StudioClaim.StatePending;
                existing.MindbodyId = reconcile ? existing.MindbodyId : null;
                existing.UpdatedUtc = _time.GetUtcNow().UtcDateTime;
                existing.Version++;
                try
                {
                    await _db.SaveChangesAsync(ct);
                    Current = existing; Existing = null;
                    return reconcile ? ClaimResult.AcquiredNeedsReconcile : ClaimResult.Acquired;
                }
                catch (DbUpdateConcurrencyException)
                {
                    _db.Entry(existing).State = EntityState.Detached;   // somebody else moved it first: look again
                    continue;
                }
            }
            return ClaimResult.Existing;
        }
        Existing = await FindAsync(key, ct);
        return ClaimResult.Existing;
    }

    public Task CompleteAsync(StudioClaim claim, string mindbodyId, CancellationToken ct)
    {
        claim.State = StudioClaim.StateDone;
        claim.MindbodyId = mindbodyId;
        claim.UpdatedUtc = _time.GetUtcNow().UtcDateTime;
        claim.Version++;
        return _db.SaveChangesAsync(ct);
    }

    /// <summary>The provider refused the call: the claim is released so a corrected request can try again.</summary>
    public async Task ReleaseAsync(StudioClaim claim, CancellationToken ct)
    {
        _db.StudioClaims.Remove(claim);
        try { await _db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { _db.Entry(claim).State = EntityState.Detached; }
    }

    /// <summary>Moves a Done claim to a new state; the concurrency token lets only one caller win.</summary>
    public async Task<bool> TryTransitionAsync(StudioClaim claim, string from, string to, CancellationToken ct)
    {
        if (claim.State != from) return false;
        claim.State = to;
        claim.UpdatedUtc = _time.GetUtcNow().UtcDateTime;
        claim.Version++;
        try { await _db.SaveChangesAsync(ct); return true; }
        catch (DbUpdateConcurrencyException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            return false;
        }
    }

    public async Task<StudioClaim?> ReloadAsync(string key, CancellationToken ct)
    {
        var tracked = _db.ChangeTracker.Entries<StudioClaim>().FirstOrDefault(e => e.Entity.Key == key);
        if (tracked is not null) tracked.State = EntityState.Detached;
        return await _db.StudioClaims.FirstOrDefaultAsync(c => c.Key == key, ct);
    }

    public bool IsStalePending(StudioClaim c) =>
        c.State == StudioClaim.StatePending && _time.GetUtcNow().UtcDateTime - c.UpdatedUtc > PendingStaleAfter;
}

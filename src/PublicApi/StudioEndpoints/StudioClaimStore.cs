using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public enum ClaimOutcome
{
    /// <summary>This caller holds the claim and may call the studio.</summary>
    Acquired,
    /// <summary>This caller holds the claim, but an earlier attempt never finished: settle it first.</summary>
    AcquiredStale,
    /// <summary>The work is already done: answer with what was stored.</summary>
    Replay,
    /// <summary>Another request is doing it right now.</summary>
    InProgress,
}

/// <summary>
/// Claims kept in the catalog database. A claim is an INSERT of a row whose primary key is the
/// claim key: the store refuses the second INSERT, and that refusal (DbUpdateException) is
/// what stops a second caller before it reaches the studio. A claim that was cancelled, or
/// that was left Pending by a crashed request, is taken over with a concurrency-checked update.
/// </summary>
public class StudioClaimStore
{
    /// <summary>Longer than any request is allowed to run, so a live request is never taken over.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan WaitFor = TimeSpan.FromSeconds(12);

    private readonly CatalogContext _db;
    private readonly TimeProvider _time;

    public StudioClaimStore(CatalogContext db, TimeProvider time)
    {
        _db = db;
        _time = time;
    }

    /// <summary>
    /// The store's refusal of a second claim: a primary-key violation. SQL Server reports it as a
    /// DbUpdateException; the in-memory provider lets the raw "same key" ArgumentException through.
    /// </summary>
    private static bool IsDuplicateKey(Exception ex) => ex is DbUpdateException or ArgumentException or InvalidOperationException;

    // ---- bookings --------------------------------------------------------------------------

    public async Task<(ClaimOutcome Outcome, StudioBookingClaim Claim)> ClaimBookingAsync(
        string key, string identity, string kind, CancellationToken ct, int depth = 0)
    {
        var claim = new StudioBookingClaim
        {
            Key = key, IdentityName = identity, Kind = kind,
            State = StudioBookingClaim.Pending, UpdatedUtc = _time.GetUtcNow(),
        };
        try
        {
            _db.StudioBookingClaims.Add(claim);
            await _db.SaveChangesAsync(ct);
            return (ClaimOutcome.Acquired, claim);
        }
        catch (Exception ex) when (IsDuplicateKey(ex))
        {
            _db.Entry(claim).State = EntityState.Detached;
        }

        var existing = await _db.StudioBookingClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
        if (existing is null)
        {
            // released in between: claim again (once) - anything else is not a duplicate, so it is a real failure
            if (depth > 0) throw new InvalidOperationException("The booking claim could not be stored.");
            return await ClaimBookingAsync(key, identity, kind, ct, depth + 1);
        }

        if (existing.State == StudioBookingClaim.Done)
            return (ClaimOutcome.Replay, existing);

        var takeOver = existing.State == StudioBookingClaim.Cancelled
            ? ClaimOutcome.Acquired
            : (_time.GetUtcNow() - existing.UpdatedUtc > StaleAfter ? ClaimOutcome.AcquiredStale : ClaimOutcome.InProgress);
        if (takeOver == ClaimOutcome.InProgress)
            return (ClaimOutcome.InProgress, existing);

        var tracked = await _db.StudioBookingClaims.FirstAsync(c => c.Key == key, ct);
        tracked.State = StudioBookingClaim.Pending;
        tracked.MindbodyId = null;
        tracked.Attempt++;
        tracked.UpdatedUtc = _time.GetUtcNow();
        try
        {
            await _db.SaveChangesAsync(ct);
            return (takeOver, tracked);
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.Entry(tracked).State = EntityState.Detached;
            return (ClaimOutcome.InProgress, existing);
        }
    }

    /// <summary>Waits for the request that holds the claim to finish; null when it never does in time.</summary>
    public async Task<StudioBookingClaim?> WaitForBookingAsync(string key, CancellationToken ct)
    {
        var until = _time.GetUtcNow() + WaitFor;
        while (_time.GetUtcNow() < until)
        {
            await Task.Delay(400, ct);
            var row = await _db.StudioBookingClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
            if (row is null || row.State != StudioBookingClaim.Pending)
                return row;
        }
        return null;
    }

    public async Task CompleteBookingAsync(StudioBookingClaim claim, long? mindbodyId, CancellationToken ct)
    {
        claim.State = StudioBookingClaim.Done;
        claim.MindbodyId = mindbodyId;
        claim.UpdatedUtc = _time.GetUtcNow();
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>The studio refused (or provably never saw) the write: give the claim back.</summary>
    public async Task ReleaseBookingAsync(StudioBookingClaim claim)
    {
        try
        {
            _db.StudioBookingClaims.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateException)
        {
            _db.Entry(claim).State = EntityState.Detached; // someone else took it over: not ours to remove
        }
    }

    public Task<StudioBookingClaim?> FindBookingByKeyAsync(string key, CancellationToken ct) =>
        _db.StudioBookingClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);

    public Task<StudioBookingClaim?> FindBookingAsync(string identity, string kind, long mindbodyId, CancellationToken ct) =>
        _db.StudioBookingClaims.FirstOrDefaultAsync(
            c => c.IdentityName == identity && c.Kind == kind && c.MindbodyId == mindbodyId, ct);

    public async Task MarkCancelledAsync(StudioBookingClaim claim)
    {
        claim.State = StudioBookingClaim.Cancelled;
        claim.UpdatedUtc = _time.GetUtcNow();
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateException)
        {
            _db.Entry(claim).State = EntityState.Detached;
        }
    }

    // ---- client links ----------------------------------------------------------------------

    public Task<StudioClientLink?> FindLinkAsync(string identity, CancellationToken ct) =>
        _db.StudioClientLinks.AsNoTracking().FirstOrDefaultAsync(l => l.IdentityName == identity, ct);

    public async Task<(ClaimOutcome Outcome, StudioClientLink Link)> ClaimLinkAsync(
        string identity, string clientId, int homeLocationId, CancellationToken ct, int depth = 0)
    {
        var link = new StudioClientLink
        {
            IdentityName = identity, MindbodyClientId = clientId, HomeLocationId = homeLocationId,
            State = StudioClientLink.Pending, UpdatedUtc = _time.GetUtcNow(),
        };
        try
        {
            _db.StudioClientLinks.Add(link);
            await _db.SaveChangesAsync(ct);
            return (ClaimOutcome.Acquired, link);
        }
        catch (Exception ex) when (IsDuplicateKey(ex))
        {
            _db.Entry(link).State = EntityState.Detached;
        }

        var existing = await _db.StudioClientLinks.AsNoTracking().FirstOrDefaultAsync(l => l.IdentityName == identity, ct);
        if (existing is null)
        {
            if (depth > 0) throw new InvalidOperationException("The client claim could not be stored.");
            return await ClaimLinkAsync(identity, clientId, homeLocationId, ct, depth + 1);
        }
        if (existing.State == StudioClientLink.Done)
            return (ClaimOutcome.Replay, existing);
        if (_time.GetUtcNow() - existing.UpdatedUtc <= StaleAfter)
            return (ClaimOutcome.InProgress, existing);

        var tracked = await _db.StudioClientLinks.FirstAsync(l => l.IdentityName == identity, ct);
        tracked.Attempt++;
        tracked.HomeLocationId = homeLocationId;
        tracked.MindbodyClientId = clientId;
        tracked.UpdatedUtc = _time.GetUtcNow();
        try
        {
            await _db.SaveChangesAsync(ct);
            return (ClaimOutcome.AcquiredStale, tracked);
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.Entry(tracked).State = EntityState.Detached;
            return (ClaimOutcome.InProgress, existing);
        }
    }

    public async Task<StudioClientLink?> WaitForLinkAsync(string identity, CancellationToken ct)
    {
        var until = _time.GetUtcNow() + WaitFor;
        while (_time.GetUtcNow() < until)
        {
            await Task.Delay(400, ct);
            var row = await _db.StudioClientLinks.AsNoTracking().FirstOrDefaultAsync(l => l.IdentityName == identity, ct);
            if (row is null || row.State != StudioClientLink.Pending)
                return row;
        }
        return null;
    }

    public async Task CompleteLinkAsync(StudioClientLink link, string clientId, CancellationToken ct)
    {
        link.State = StudioClientLink.Done;
        link.MindbodyClientId = clientId;
        link.UpdatedUtc = _time.GetUtcNow();
        await _db.SaveChangesAsync(ct);
    }

    public async Task ReleaseLinkAsync(StudioClientLink link)
    {
        try
        {
            _db.StudioClientLinks.Remove(link);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateException)
        {
            _db.Entry(link).State = EntityState.Detached;
        }
    }
}

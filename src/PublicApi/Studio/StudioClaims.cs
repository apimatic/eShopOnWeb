using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Data.Studio;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>What a studio write produced: the JSON answer replayed to every caller of the same intent.</summary>
public sealed record StudioOutcome(string Json, long? BookingId);

/// <summary>
/// Claim-first execution of studio writes. One request wins the claim (an insert on the primary key) and
/// acts on Mindbody; an identical request, however it arrives, waits for the winner's recorded answer and
/// returns it as its own success.
/// </summary>
public class StudioClaims
{
    /// <summary>A Pending claim older than this belongs to a call that can no longer be running.</summary>
    private static readonly TimeSpan Abandoned = MindbodyGateway.CallBudget + TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PollEvery = TimeSpan.FromMilliseconds(250);

    private readonly CatalogContext _db;
    private readonly TimeProvider _time;
    private readonly ILogger<StudioClaims> _logger;

    public StudioClaims(CatalogContext db, TimeProvider time, ILogger<StudioClaims> logger)
    {
        _db = db;
        _time = time;
        _logger = logger;
    }

    public async Task<StudioOutcome?> FindCompleted(string key, string user, CancellationToken ct)
    {
        var row = await _db.StudioOperationClaims.AsNoTracking().FirstOrDefaultAsync(c => c.ClaimKey == key, ct);
        if (row is null || row.State != StudioOperationClaim.Completed) return null;
        if (!string.Equals(row.UserName, user, StringComparison.OrdinalIgnoreCase))
            throw StudioException.NotFound("There is no such booking.");
        return new StudioOutcome(row.ResultJson ?? "{}", row.BookingId);
    }

    /// <summary>
    /// Runs <paramref name="work"/> once per <paramref name="key"/>. <paramref name="reconcile"/> re-reads Mindbody
    /// and returns the outcome if the write already happened (a lost answer, a duplicate Mindbody already holds),
    /// or null if it did not.
    /// </summary>
    public async Task<StudioOutcome> RunOnce(string key, string kind, string user,
        Func<Task<StudioOutcome>> work, Func<Task<StudioOutcome?>> reconcile, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (await TryInsert(key, kind, user, ct))
                return await Win(key, work, reconcile);

            var row = await _db.StudioOperationClaims.AsNoTracking().FirstOrDefaultAsync(c => c.ClaimKey == key, ct);
            if (row is null) continue; // released between our insert and our read: claim again

            if (!string.Equals(row.UserName, user, StringComparison.OrdinalIgnoreCase))
                throw StudioException.NotFound("There is no such booking.");

            switch (row.State)
            {
                case StudioOperationClaim.Completed:
                    return new StudioOutcome(row.ResultJson ?? "{}", row.BookingId);

                case StudioOperationClaim.Pending:
                    if (_time.GetUtcNow().UtcDateTime - row.UpdatedUtc > Abandoned)
                        await SetState(key, StudioOperationClaim.Unknown, row.UpdatedUtc);
                    else
                        await Task.Delay(PollEvery, _time, ct);
                    break;

                default: // Unknown: a previous attempt may or may not have acted. Look before sending anything.
                    var found = await Reconcile(reconcile);
                    if (found is not null)
                    {
                        await Complete(key, found);
                        return found;
                    }
                    // Not booked: free the key so one caller (this one, next loop) sends it.
                    await Release(key);
                    break;
            }
        }
    }

    private async Task<StudioOutcome> Win(string key, Func<Task<StudioOutcome>> work, Func<Task<StudioOutcome?>> reconcile)
    {
        // The claim is ours: do not let a disconnecting caller stop us recording what happened.
        try
        {
            StudioOutcome outcome;
            try
            {
                outcome = await work();
            }
            catch (StudioUnknownOutcomeException)
            {
                // The connection failed after the request may have landed: settle it here, before answering.
                var found = await Reconcile(reconcile);
                if (found is null)
                {
                    await SetState(key, StudioOperationClaim.Unknown, null);
                    throw;
                }
                outcome = found;
            }
            catch (StudioException ex) when (ex.StatusCode is >= 400 and < 500)
            {
                // Mindbody refused. If it refused because it already holds this very booking, that is success.
                var found = await Reconcile(reconcile);
                if (found is null) throw;
                outcome = found;
            }
            await Complete(key, outcome);
            return outcome;
        }
        catch (StudioUnknownOutcomeException)
        {
            throw; // claim already left Unknown for the next identical request to settle
        }
        catch (OperationCanceledException)
        {
            await SetState(key, StudioOperationClaim.Unknown, null);
            throw;
        }
        catch (Exception)
        {
            // Refused (or failed before anything was sent): free the key so a later request is a new intent.
            await Release(key);
            throw;
        }
    }

    private async Task<StudioOutcome?> Reconcile(Func<Task<StudioOutcome?>> reconcile)
    {
        try
        {
            return await reconcile();
        }
        catch (StudioException ex)
        {
            _logger.LogWarning(ex, "Could not re-read Mindbody to settle a write");
            return null;
        }
    }

    private async Task<bool> TryInsert(string key, string kind, string user, CancellationToken ct)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var entity = new StudioOperationClaim
        {
            ClaimKey = key, Kind = kind, UserName = user, State = StudioOperationClaim.Pending,
            CreatedUtc = now, UpdatedUtc = now,
        };
        _db.StudioOperationClaims.Add(entity);
        try
        {
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.Entry(entity).State = EntityState.Detached;
            var exists = await _db.StudioOperationClaims.AsNoTracking().AnyAsync(c => c.ClaimKey == key, ct);
            if (!exists) throw;
            return false;
        }
    }

    private async Task Complete(string key, StudioOutcome outcome)
    {
        var row = await _db.StudioOperationClaims.FirstOrDefaultAsync(c => c.ClaimKey == key);
        if (row is null) return;
        row.State = StudioOperationClaim.Completed;
        row.ResultJson = outcome.Json;
        row.BookingId = outcome.BookingId;
        row.UpdatedUtc = _time.GetUtcNow().UtcDateTime;
        await _db.SaveChangesAsync();
    }

    private async Task SetState(string key, string state, DateTime? onlyIfUpdatedAt)
    {
        var row = await _db.StudioOperationClaims.FirstOrDefaultAsync(c => c.ClaimKey == key);
        if (row is null || row.State == StudioOperationClaim.Completed) return;
        if (onlyIfUpdatedAt is not null && row.UpdatedUtc != onlyIfUpdatedAt) return;
        row.State = state;
        row.UpdatedUtc = _time.GetUtcNow().UtcDateTime;
        await _db.SaveChangesAsync();
    }

    public async Task Release(string key)
    {
        var row = await _db.StudioOperationClaims.FirstOrDefaultAsync(c => c.ClaimKey == key);
        if (row is null) return;
        _db.StudioOperationClaims.Remove(row);
        await _db.SaveChangesAsync();
    }

    /// <summary>A cancelled booking can be booked again: forget the claims that booked it.</summary>
    public async Task ReleaseBookingClaims(long bookingId)
    {
        var rows = await _db.StudioOperationClaims
            .Where(c => c.BookingId == bookingId && c.Kind != KindCancelClass && c.Kind != KindCancelAppointment)
            .ToListAsync();
        if (rows.Count == 0) return;
        _db.StudioOperationClaims.RemoveRange(rows);
        await _db.SaveChangesAsync();
    }

    public const string KindClient = "client";
    public const string KindBookClass = "book-class";
    public const string KindBookAppointment = "book-appointment";
    public const string KindCancelClass = "cancel-class";
    public const string KindCancelAppointment = "cancel-appointment";
}

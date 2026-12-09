using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Claim -> Mindbody call -> record the result. Two identical requests (the mobile app resends when it hears
/// nothing) are one intent: the second waits for the first and returns the same success.
/// </summary>
public sealed class StudioClaims
{
    private static readonly TimeSpan InProgressStale = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SucceededTtl = TimeSpan.FromMinutes(10);

    private readonly CatalogContext _db;
    private readonly ILogger<StudioClaims> _logger;

    public StudioClaims(CatalogContext db, ILogger<StudioClaims> logger)
    {
        _db = db;
        _logger = logger;
    }

    /// <param name="work">Receives <c>reconcile</c> = true when a stale or unknown claim was taken over:
    /// the work must first look in Mindbody for what the earlier attempt may have done.</param>
    public async Task<string> RunAsync(string key, string kind, string username,
        Func<bool, Task<(string Json, string? BookingId)>> work, CancellationToken ct)
    {
        var reconcile = false;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (await TryInsertAsync(key, kind, username)) break;

            var row = await _db.StudioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.ClaimKey == key, CancellationToken.None);
            if (row == null) continue; // released in the meantime: claim it ourselves
            var age = DateTime.UtcNow - row.UpdatedUtc;

            if (row.State == StudioClaimStates.Succeeded && age < SucceededTtl && row.ResultJson != null)
            {
                _logger.LogInformation("Studio claim {Kind} already succeeded: returning the first result", kind);
                return row.ResultJson;
            }
            if (row.State == StudioClaimStates.InProgress && age < InProgressStale)
            {
                await Task.Delay(250, ct); // the first request is working: wait for its result
                continue;
            }
            if (await TryTakeOverAsync(key, row.UpdatedUtc)) reconcile = true;
        }

        try
        {
            var (json, bookingId) = await work(reconcile);
            await SetStateAsync(key, StudioClaimStates.Succeeded, json, bookingId);
            return json;
        }
        catch (StudioException ex) when (ex.Status < 500)
        {
            await DeleteAsync(key); // Mindbody refused: free the key
            throw;
        }
        catch (Exception ex) when (ex is StudioException or OperationCanceledException or UnknownOutcomeException)
        {
            await SetStateAsync(key, StudioClaimStates.Unknown, null, null); // may have happened: settle on the next request
            throw;
        }
        catch (Exception)
        {
            await DeleteAsync(key);
            throw;
        }
    }

    /// <summary>Frees the booking claims of a cancelled booking, so a later re-booking is allowed.</summary>
    public async Task ReleaseBookingAsync(string username, string bookingId)
    {
        _db.ChangeTracker.Clear();
        var rows = await _db.StudioClaims.Where(c => c.Username == username && c.BookingId == bookingId && !c.Kind.StartsWith("cancel")).ToListAsync(CancellationToken.None);
        if (rows.Count == 0) return;
        _db.StudioClaims.RemoveRange(rows);
        try { await _db.SaveChangesAsync(CancellationToken.None); }
        catch (DbUpdateException) { _db.ChangeTracker.Clear(); }
    }

    private async Task<bool> TryInsertAsync(string key, string kind, string username)
    {
        _db.ChangeTracker.Clear();
        var now = DateTime.UtcNow;
        _db.StudioClaims.Add(new StudioClaim { ClaimKey = key, Kind = kind, Username = username, State = StudioClaimStates.InProgress, CreatedUtc = now, UpdatedUtc = now });
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.ChangeTracker.Clear();
            return false;
        }
    }

    private async Task<bool> TryTakeOverAsync(string key, DateTime seenUpdatedUtc)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioClaims.FirstOrDefaultAsync(c => c.ClaimKey == key, CancellationToken.None);
        if (row == null || row.UpdatedUtc != seenUpdatedUtc) return false;
        _db.StudioClaims.Remove(row);
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            _db.ChangeTracker.Clear();
            return false;
        }
    }

    private async Task SetStateAsync(string key, string state, string? json, string? bookingId)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioClaims.FirstOrDefaultAsync(c => c.ClaimKey == key, CancellationToken.None);
        if (row == null) return;
        row.State = state;
        row.UpdatedUtc = DateTime.UtcNow;
        if (json != null) row.ResultJson = json;
        if (bookingId != null) row.BookingId = bookingId;
        try { await _db.SaveChangesAsync(CancellationToken.None); }
        catch (DbUpdateException) { _db.ChangeTracker.Clear(); }
    }

    private async Task DeleteAsync(string key)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioClaims.FirstOrDefaultAsync(c => c.ClaimKey == key, CancellationToken.None);
        if (row == null) return;
        _db.StudioClaims.Remove(row);
        try { await _db.SaveChangesAsync(CancellationToken.None); }
        catch (DbUpdateException) { _db.ChangeTracker.Clear(); }
    }
}

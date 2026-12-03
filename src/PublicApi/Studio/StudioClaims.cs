using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Claims kept in the catalog database. The primary key refuses the second claim, so a request that is sent
/// again (the mobile app does that) never reaches Mindbody twice and is answered with the first one's result.
/// </summary>
public class StudioClaims
{
    private static readonly TimeSpan StalePending = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    private readonly CatalogContext _db;

    public StudioClaims(CatalogContext db) => _db = db;

    public Task<StudioBookingClaim?> GetAsync(string key, CancellationToken ct) =>
        _db.StudioBookingClaims.AsNoTracking().FirstOrDefaultAsync(c => c.ClaimKey == key, ct);

    /// <summary>Writes the claim. False when somebody else already holds it.</summary>
    public async Task<bool> TryClaimAsync(string key, string buyerId, string kind, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var now = DateTime.UtcNow;
            var claim = new StudioBookingClaim
            {
                ClaimKey = key, BuyerId = buyerId, Kind = kind, State = StudioBookingClaim.Pending,
                CreatedUtc = now, UpdatedUtc = now,
            };
            _db.StudioBookingClaims.Add(claim);
            try
            {
                await _db.SaveChangesAsync(ct);
                return true;
            }
            catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
            {
                _db.Entry(claim).State = EntityState.Detached;
                var existing = await GetAsync(key, CancellationToken.None);
                if (existing is null) throw;   // not a lost claim: a real failure
                // a claim left Pending by a process that died is taken over
                if (existing.State != StudioBookingClaim.Done && DateTime.UtcNow - existing.UpdatedUtc > StalePending)
                {
                    await ReleaseAsync(key);
                    continue;
                }
                return false;
            }
        }
        return false;
    }

    public async Task CompleteAsync(string key, long? bookingId, string? json)
    {
        var claim = await _db.StudioBookingClaims.FirstOrDefaultAsync(c => c.ClaimKey == key);
        if (claim is null) return;
        claim.State = StudioBookingClaim.Done;
        claim.MindbodyBookingId = bookingId;
        claim.ResultJson = json;
        claim.UpdatedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync();
    }

    public async Task MarkUnknownAsync(string key)
    {
        var claim = await _db.StudioBookingClaims.FirstOrDefaultAsync(c => c.ClaimKey == key);
        if (claim is null) return;
        claim.State = StudioBookingClaim.Unknown;
        claim.UpdatedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync();
    }

    /// <summary>Releases a claim whose call was refused (or never happened), so the request can be made again.</summary>
    public async Task ReleaseAsync(string key)
    {
        var claim = await _db.StudioBookingClaims.FirstOrDefaultAsync(c => c.ClaimKey == key);
        if (claim is null) return;
        _db.StudioBookingClaims.Remove(claim);
        try { await _db.SaveChangesAsync(); }
        catch (DbUpdateConcurrencyException) { }
        _db.Entry(claim).State = EntityState.Detached;
    }

    /// <summary>Releases every claim that recorded this booking id (so the shopper can book again after a cancel).</summary>
    public async Task ReleaseByBookingAsync(string buyerId, string kind, long bookingId)
    {
        var rows = await _db.StudioBookingClaims
            .Where(c => c.BuyerId == buyerId && c.Kind == kind && c.MindbodyBookingId == bookingId).ToListAsync();
        if (rows.Count == 0) return;
        _db.StudioBookingClaims.RemoveRange(rows);
        try { await _db.SaveChangesAsync(); }
        catch (DbUpdateConcurrencyException) { }
        foreach (var r in rows) _db.Entry(r).State = EntityState.Detached;
    }

    /// <summary>
    /// Waits for the claim holder's answer, polling within the call's budget. Returns the settled claim, or
    /// null when the holder released it (it was refused), in which case the caller claims for itself.
    /// </summary>
    public async Task<StudioBookingClaim?> AwaitSettledAsync(string key, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                var row = await GetAsync(key, ct);
                if (row is null) return null;
                if (row.State == StudioBookingClaim.Done) return row;
                if (DateTime.UtcNow - row.UpdatedUtc > StalePending) return null;
                await Task.Delay(PollInterval, ct);
            }
        }
        catch (OperationCanceledException)
        {
            throw StudioException.Conflict("the same request is still in progress; it has not failed, ask again shortly");
        }
    }

    public static string Hash(string key)
    {
        var bytes = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key));
        return Convert.ToHexString(bytes)[..32];
    }
}

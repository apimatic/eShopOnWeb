using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>What a studio write produced; used to settle a claim.</summary>
public record ClaimOutcome(string ExternalId, DateTimeOffset? Start = null, DateTimeOffset? End = null);

/// <summary>
/// Claims on studio writes, kept in the app's own database. The key is the primary key, so the store itself
/// refuses a second claim for the same write.
/// </summary>
public class StudioClaimStore
{
    private static readonly TimeSpan StalePending = TimeSpan.FromMinutes(2);

    private readonly CatalogContext _db;

    public StudioClaimStore(CatalogContext db) => _db = db;

    public static string Norm(string username) => username.Trim().ToUpperInvariant();

    /// <summary>Insert the claim. Owned=false when another caller already holds it (returned as the existing row).</summary>
    public async Task<(StudioClaim Claim, bool Owned)> TryClaimAsync(
        string key, string kind, string username, int? classId, CancellationToken ct)
    {
        var claim = new StudioClaim { Key = key, Kind = kind, Username = Norm(username), ClassId = classId };
        _db.StudioClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
            return (claim, true);
        }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException or InvalidOperationException)
        {
            // SQL Server raises DbUpdateException for a duplicate key; the in-memory store raises its own type.
            _db.Entry(claim).State = EntityState.Detached;
            var existing = await _db.StudioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
            if (existing == null) throw; // no such row: not a duplicate, a real store failure
            return (existing, false);
        }
    }

    public Task<StudioClaim?> FindAsync(string key, CancellationToken ct) =>
        _db.StudioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);

    public Task<StudioClaim?> FindByExternalIdAsync(string kind, string username, string externalId, CancellationToken ct)
    {
        var u = Norm(username);
        return _db.StudioClaims.AsNoTracking().FirstOrDefaultAsync(
            c => c.Kind == kind && c.Username == u && c.ExternalId == externalId, ct);
    }

    public static bool IsSettledOrStuck(StudioClaim c) =>
        c.State == StudioClaim.Done || c.OutcomeUnknown || DateTime.UtcNow - c.CreatedUtc > StalePending;

    /// <summary>Wait (bounded by ct) for the holder to finish or to declare its outcome unknown.</summary>
    public async Task<StudioClaim?> WaitForSettleAsync(string key, CancellationToken ct)
    {
        while (true)
        {
            var c = await FindAsync(key, ct);
            if (c == null || IsSettledOrStuck(c)) return c;
            await Task.Delay(250, ct);
        }
    }

    public async Task CompleteAsync(string key, ClaimOutcome outcome, CancellationToken ct)
    {
        var c = await _db.StudioClaims.FirstAsync(x => x.Key == key, ct);
        c.State = StudioClaim.Done;
        c.OutcomeUnknown = false;
        c.ExternalId = outcome.ExternalId;
        c.StartTime = outcome.Start ?? c.StartTime;
        c.EndTime = outcome.End ?? c.EndTime;
        await _db.SaveChangesAsync(ct);
    }

    public async Task MarkUnknownAsync(string key, CancellationToken ct)
    {
        var c = await _db.StudioClaims.FirstOrDefaultAsync(x => x.Key == key, ct);
        if (c == null) return;
        c.OutcomeUnknown = true;
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>Remove a claim (the provider refused the write, or reconciliation proved it never happened).</summary>
    public async Task ReleaseAsync(string key, CancellationToken ct)
    {
        var c = await _db.StudioClaims.FirstOrDefaultAsync(x => x.Key == key, ct);
        if (c == null) return;
        _db.StudioClaims.Remove(c);
        try { await _db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { /* someone else released it first */ }
    }
}

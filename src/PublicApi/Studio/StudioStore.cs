using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Data.Studio;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The studio's own records and the claim table. Every operation runs in its own scope/context so a refused
/// claim insert never poisons a shared change tracker.
/// </summary>
public class StudioStore
{
    /// <summary>A claim nobody finished (the process died mid-write) can be taken over after this long.</summary>
    public static readonly TimeSpan StaleClaimAfter = TimeSpan.FromSeconds(60);

    private readonly IServiceScopeFactory _scopes;
    private readonly TimeProvider _time;

    public StudioStore(IServiceScopeFactory scopes, TimeProvider time)
    {
        _scopes = scopes;
        _time = time;
    }

    private async Task<T> WithDb<T>(Func<CatalogContext, Task<T>> work)
    {
        using var scope = _scopes.CreateScope();
        return await work(scope.ServiceProvider.GetRequiredService<CatalogContext>());
    }

    public enum ClaimOutcome { Lost, Won, WonRecovered }

    /// <summary>
    /// Insert-or-fail claim (the key is the primary key). A claim that is <c>Unknown</c>, or <c>Pending</c> for
    /// longer than <see cref="StaleClaimAfter"/>, is taken over; the winner then reconciles with Mindbody first.
    /// </summary>
    public async Task<ClaimOutcome> TryClaimAsync(string key, CancellationToken ct)
    {
        var inserted = await WithDb(async db =>
        {
            db.StudioClaims.Add(new StudioClaim { Key = key, State = "Pending", CreatedAt = _time.GetUtcNow() });
            try { await db.SaveChangesAsync(ct); return true; }
            catch (Exception ex) when (ex is not OperationCanceledException) { return false; }
        });
        if (inserted) return ClaimOutcome.Won;

        return await WithDb(async db =>
        {
            var existing = await db.StudioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
            if (existing is null) return ClaimOutcome.Lost; // released meanwhile: the caller loops again
            var takeover = existing.State == "Unknown" ||
                           (existing.State == "Pending" && _time.GetUtcNow() - existing.CreatedAt > StaleClaimAfter);
            if (!takeover) return ClaimOutcome.Lost;
            try
            {
                // Optimistic: only one taker can delete the exact row it read.
                db.StudioClaims.Remove(existing);
                await db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { return ClaimOutcome.Lost; }
            return await TryClaimAsync(key, ct) == ClaimOutcome.Won ? ClaimOutcome.WonRecovered : ClaimOutcome.Lost;
        });
    }

    public Task ReleaseClaimAsync(string key) => WithDb(async db =>
    {
        var c = await db.StudioClaims.FirstOrDefaultAsync(x => x.Key == key);
        if (c is not null)
        {
            db.StudioClaims.Remove(c);
            try { await db.SaveChangesAsync(); } catch (DbUpdateException) { }
        }
        return 0;
    });

    public Task SetClaimStateAsync(string key, string state) => WithDb(async db =>
    {
        var c = await db.StudioClaims.FirstOrDefaultAsync(x => x.Key == key);
        if (c is not null) { c.State = state; await db.SaveChangesAsync(); }
        return 0;
    });

    public Task<StudioClient?> GetClientAsync(string userId, CancellationToken ct) => WithDb(db =>
        db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserId == userId, ct));

    public Task SaveClientAsync(StudioClient client) => WithDb(async db =>
    {
        if (!await db.StudioClients.AnyAsync(c => c.UserId == client.UserId))
        {
            db.StudioClients.Add(client);
            await db.SaveChangesAsync();
        }
        return 0;
    });

    /// <summary>The booked booking recorded under a claim key, if any.</summary>
    public Task<StudioBooking?> GetBookedByClaimAsync(string claimKey, CancellationToken ct) => WithDb(db =>
        db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.ClaimKey == claimKey && b.Status == "Booked", ct));

    public Task<StudioBooking?> GetBookingAsync(Guid id, CancellationToken ct) => WithDb(db =>
        db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.Id == id, ct));

    public Task SaveBookingAsync(StudioBooking booking) => WithDb(async db =>
    {
        db.StudioBookings.Add(booking);
        await db.SaveChangesAsync();
        return 0;
    });

    public Task MarkCancelledAsync(Guid id) => WithDb(async db =>
    {
        var b = await db.StudioBookings.FirstAsync(x => x.Id == id);
        b.Status = "Cancelled";
        await db.SaveChangesAsync();
        return 0;
    });
}

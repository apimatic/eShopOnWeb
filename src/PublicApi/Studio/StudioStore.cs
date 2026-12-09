using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Persistence for the studio integration. Every operation runs in its own scope so a refused insert
/// (the claim already exists) never leaves a half-tracked entity behind.
/// </summary>
public sealed class StudioStore
{
    private static readonly TimeSpan StaleClaim = TimeSpan.FromMinutes(2);

    private readonly IServiceScopeFactory _scopes;
    private readonly TimeProvider _time;

    public StudioStore(IServiceScopeFactory scopes, TimeProvider time)
    {
        _scopes = scopes;
        _time = time;
    }

    private async Task<T> With<T>(Func<CatalogContext, Task<T>> work)
    {
        using var scope = _scopes.CreateScope();
        return await work(scope.ServiceProvider.GetRequiredService<CatalogContext>());
    }

    // ---- claims: insert-or-fail on the primary key; the winner records its result, the loser returns it.

    /// <summary>Runs <paramref name="work"/> once per key; identical requests get the first one's result.</summary>
    public async Task<T> RunOnce<T>(string key, Func<Task<T>> work, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 8; attempt++)
        {
            if (await TryInsertClaim(key))
            {
                try
                {
                    var result = await work();
                    await With(async db =>
                    {
                        var claim = await db.StudioClaims.FindAsync(key);
                        if (claim != null)
                        {
                            claim.Done = true;
                            claim.ResultJson = JsonSerializer.Serialize(result);
                            await db.SaveChangesAsync();
                        }
                        return 0;
                    });
                    return result;
                }
                catch
                {
                    await ReleaseClaim(key);   // refused or unsettled: the next identical request starts afresh
                    throw;
                }
            }

            var json = await AwaitResult(key, ct);
            if (json != null) return JsonSerializer.Deserialize<T>(json)!;
            // The first request released its claim: loop and take it ourselves.
        }
        throw new StudioException(503, "The studio is busy with the same request; try again shortly.");
    }

    private async Task<bool> TryInsertClaim(string key)
    {
        try
        {
            return await With(async db =>
            {
                db.StudioClaims.Add(new StudioClaim { Key = key, CreatedUtc = _time.GetUtcNow().UtcDateTime });
                await db.SaveChangesAsync();
                return true;
            });
        }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException or InvalidOperationException)   // the key already exists (the in-memory store reports it differently)
        {
            return false;
        }
    }

    private async Task<string?> AwaitResult(string key, CancellationToken ct)
    {
        while (true)
        {
            var claim = await With(db => db.StudioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct));
            if (claim == null) return null;
            if (claim.Done) return claim.ResultJson;
            if (_time.GetUtcNow().UtcDateTime - claim.CreatedUtc > StaleClaim)
            {
                await ReleaseClaim(key);   // the process that held it is gone
                return null;
            }
            await Task.Delay(150, ct);
        }
    }

    public Task ReleaseClaim(string key) => With(async db =>
    {
        var claim = await db.StudioClaims.FindAsync(key);
        if (claim == null) return 0;
        db.StudioClaims.Remove(claim);
        try { await db.SaveChangesAsync(); } catch (DbUpdateConcurrencyException) { /* someone else released it */ }
        return 0;
    });

    // ---- clients

    public Task<StudioClient?> GetClient(string userName, CancellationToken ct) =>
        With(db => db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserName == userName, ct));

    public async Task<bool> TryInsertClient(string userName, int homeLocationId)
    {
        try
        {
            return await With(async db =>
            {
                db.StudioClients.Add(new StudioClient
                {
                    UserName = userName, HomeLocationId = homeLocationId, Ready = false,
                    CreatedUtc = _time.GetUtcNow().UtcDateTime,
                });
                await db.SaveChangesAsync();
                return true;
            });
        }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException or InvalidOperationException)   // the key already exists (the in-memory store reports it differently)
        {
            return false;
        }
    }

    public async Task<StudioClient?> AwaitClient(string userName, CancellationToken ct)
    {
        while (true)
        {
            var c = await GetClient(userName, ct);
            if (c == null || c.Ready) return c;
            if (_time.GetUtcNow().UtcDateTime - c.CreatedUtc > StaleClaim)
            {
                await DeleteClient(userName);
                return null;
            }
            await Task.Delay(150, ct);
        }
    }

    public Task CompleteClient(string userName, string mindbodyClientId) => With(async db =>
    {
        var c = await db.StudioClients.FindAsync(userName);
        if (c == null) return 0;
        c.MindbodyClientId = mindbodyClientId;
        c.Ready = true;
        await db.SaveChangesAsync();
        return 0;
    });

    public Task DeleteClient(string userName) => With(async db =>
    {
        var c = await db.StudioClients.FindAsync(userName);
        if (c == null || c.Ready) return 0;
        db.StudioClients.Remove(c);
        try { await db.SaveChangesAsync(); } catch (DbUpdateConcurrencyException) { }
        return 0;
    });

    // ---- bookings

    public Task AddBooking(StudioBooking booking) => With(async db =>
    {
        if (await db.StudioBookings.AnyAsync(b => b.Kind == booking.Kind && b.MindbodyId == booking.MindbodyId))
            return 0;
        db.StudioBookings.Add(booking);
        await db.SaveChangesAsync();
        return 0;
    });

    public Task<StudioBooking?> GetBooking(string kind, long id, CancellationToken ct) =>
        With(db => db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.Kind == kind && b.MindbodyId == id, ct));

    public Task MarkCancelled(string kind, long id) => With(async db =>
    {
        var b = await db.StudioBookings.FindAsync(kind, id);
        if (b == null) return 0;
        b.CancelledUtc = _time.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync();
        return 0;
    });
}

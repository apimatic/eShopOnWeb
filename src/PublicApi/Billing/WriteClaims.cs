using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Claim -> Maxio call -> record result. Two identical requests share one Maxio write and the same success.
/// The claim is an insert-or-fail row (primary key) in the catalog database.
/// </summary>
public class WriteClaims
{
    private static readonly TimeSpan ClaimLifetime = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    private readonly CatalogContext _db;

    public WriteClaims(CatalogContext db)
    {
        _db = db;
    }

    public async Task<T> RunAsync<T>(string key, Func<Task<T>> work, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();

            if (await TryClaimAsync(key, ct))
            {
                try
                {
                    var result = await work();
                    await CompleteAsync(key, JsonSerializer.Serialize(result), ct);
                    return result;
                }
                catch
                {
                    // the write did not succeed: free the key for the next request
                    await ReleaseAsync(key);
                    throw;
                }
            }

            // somebody else holds the claim: wait for the result they record
            var (state, json) = await ReadClaimAsync(key, ct);
            while (state == ClaimState.Pending)
            {
                await Task.Delay(PollInterval, ct);
                (state, json) = await ReadClaimAsync(key, ct);
            }

            if (state == ClaimState.Completed && json is not null)
            {
                var shared = JsonSerializer.Deserialize<T>(json);
                if (shared is not null)
                    return shared;
            }
            // released (or expired) claim: loop and try to claim it ourselves
        }
    }

    private enum ClaimState { Pending, Completed, Gone }

    private async Task<bool> TryClaimAsync(string key, CancellationToken ct)
    {
        // clear an expired claim first so the next legitimate request is not refused
        var stale = await _db.MaxioWriteClaims.AsNoTracking().FirstOrDefaultAsync(c => c.ClaimKey == key, ct);
        if (stale is not null && stale.ExpiresAtUtc < DateTime.UtcNow)
            await ReleaseAsync(key);

        var claim = new MaxioWriteClaim { ClaimKey = key, ExpiresAtUtc = DateTime.UtcNow.Add(ClaimLifetime) };
        _db.MaxioWriteClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException or InvalidOperationException)
        {
            // key already claimed (the in-memory provider reports it as ArgumentException)
            _db.Entry(claim).State = EntityState.Detached;
            return false;
        }
    }

    private async Task CompleteAsync(string key, string json, CancellationToken ct)
    {
        var row = await _db.MaxioWriteClaims.FirstAsync(c => c.ClaimKey == key, CancellationToken.None);
        row.Completed = true;
        row.ResultJson = json;
        row.ExpiresAtUtc = DateTime.UtcNow.Add(ClaimLifetime);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task ReleaseAsync(string key)
    {
        var row = await _db.MaxioWriteClaims.FirstOrDefaultAsync(c => c.ClaimKey == key);
        if (row is null)
            return;
        _db.MaxioWriteClaims.Remove(row);
        try
        {
            await _db.SaveChangesAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            // already released by someone else
            _db.Entry(row).State = EntityState.Detached;
        }
    }

    private async Task<(ClaimState, string?)> ReadClaimAsync(string key, CancellationToken ct)
    {
        var row = await _db.MaxioWriteClaims.AsNoTracking().FirstOrDefaultAsync(c => c.ClaimKey == key, ct);
        if (row is null)
            return (ClaimState.Gone, null);
        if (row.Completed)
            return (ClaimState.Completed, row.ResultJson);
        if (row.ExpiresAtUtc < DateTime.UtcNow)
            return (ClaimState.Gone, null);
        return (ClaimState.Pending, null);
    }
}

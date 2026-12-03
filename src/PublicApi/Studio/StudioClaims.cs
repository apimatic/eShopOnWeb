using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Claim, call, record. Every studio write first inserts a <see cref="StudioClaim"/> whose primary key is the write's identity,
/// so a second request for the same thing (the app's retry, a double tap, another instance) is refused by the store before it
/// can reach Mindbody, and is answered with what the first one produced.
/// </summary>
public sealed class StudioClaims
{
    private static readonly TimeSpan PollEvery = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(60);
    private readonly CatalogContext _db;

    public StudioClaims(CatalogContext db) => _db = db;

    /// <summary>A reference derived from the claim's identity, stable across retries, never random.</summary>
    public static string ReferenceFor(string key) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..32];

    /// <param name="work">The write. A <see cref="StudioException"/> with <c>Ambiguous</c> means it may have landed.</param>
    /// <param name="settle">Re-reads Mindbody: the result when the write landed, null when it provably did not, a throw when it cannot tell.</param>
    public async Task<T> RunAsync<T>(string key, string shopper, Func<CancellationToken, Task<T>> work,
        Func<CancellationToken, Task<T?>> settle, CancellationToken ct) where T : class
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var claim = new StudioClaim { Key = key, Shopper = shopper, State = StudioClaim.Pending, UpdatedUtc = DateTimeOffset.UtcNow };
            try
            {
                _db.StudioClaims.Add(claim);
                await _db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)   // SQL Server: DbUpdateException; in-memory: its own key error

            {
                _db.Entry(claim).State = EntityState.Detached;
                var existing = await _db.StudioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
                if (existing is null) throw;              // the insert failed for another reason: a real store failure

                var answered = await AnswerFromExistingAsync(key, existing, work, settle, ct);
                if (answered is not null) return answered.Value.Result!;
                continue;                                    // the first request was refused and released: take the claim ourselves
            }
            return await ExecuteAsync(claim, work, settle, ct);
        }
    }

    private async Task<(T? Result, bool Has)?> AnswerFromExistingAsync<T>(string key, StudioClaim existing, Func<CancellationToken, Task<T>> work,
        Func<CancellationToken, Task<T?>> settle, CancellationToken ct) where T : class
    {
        while (true)
        {
            if (existing.State == StudioClaim.Done)
                return (JsonSerializer.Deserialize<T>(existing.ResultJson!, StudioJson.Options), true);

            var stale = DateTimeOffset.UtcNow - existing.UpdatedUtc > StaleAfter;
            if (existing.State == StudioClaim.Unknown || stale)
            {
                // The first caller is gone or never learned the outcome. Exactly one caller takes it over (concurrency token).
                var mine = await _db.StudioClaims.FirstOrDefaultAsync(c => c.Key == key, ct);
                if (mine is null) return null;
                mine.ClaimId = Guid.NewGuid();
                mine.UpdatedUtc = DateTimeOffset.UtcNow;
                try { await _db.SaveChangesAsync(ct); }
                catch (DbUpdateConcurrencyException) { _db.Entry(mine).State = EntityState.Detached; goto reread; }
                return await SettleTakenOverAsync(mine, settle, ct);
            }

            reread:
            try { await Task.Delay(PollEvery, ct); }
            catch (OperationCanceledException)
            {
                throw StudioException.Conflict("The same request is still being processed; ask again in a moment.", "InProgress");
            }
            var fresh = await _db.StudioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, CancellationToken.None);
            if (fresh is null) return null;
            existing = fresh;
        }
    }

    private async Task<(T? Result, bool Has)?> SettleTakenOverAsync<T>(StudioClaim mine, Func<CancellationToken, Task<T?>> settle, CancellationToken ct) where T : class
    {
        T? found;
        try { found = await settle(ct); }
        catch (Exception ex) when (ex is StudioException or OperationCanceledException)
        {
            await SaveStateAsync(mine, StudioClaim.Unknown, null);
            throw StudioException.Conflict("The earlier request's outcome is still being confirmed; ask again shortly.", "OutcomeUnknown");
        }
        if (found is null)
        {
            await ReleaseAsync(mine);
            return null;
        }
        await SaveStateAsync(mine, StudioClaim.Done, JsonSerializer.Serialize(found, StudioJson.Options));
        return (found, true);
    }

    private async Task<T> ExecuteAsync<T>(StudioClaim claim, Func<CancellationToken, Task<T>> work, Func<CancellationToken, Task<T?>> settle,
        CancellationToken ct) where T : class
    {
        try
        {
            var result = await work(ct);
            await SaveStateAsync(claim, StudioClaim.Done, JsonSerializer.Serialize(result, StudioJson.Options));
            return result;
        }
        catch (StudioException ex) when (ex.Ambiguous)
        {
            // The connection failed after Mindbody may have acted: settle it here, before answering.
            T? found;
            try { found = await settle(ct); }
            catch (Exception settleFailure) when (settleFailure is StudioException or OperationCanceledException)
            {
                await SaveStateAsync(claim, StudioClaim.Unknown, null);
                throw StudioException.Conflict("The studio did not confirm whether this went through; repeating the request will settle it.", "OutcomeUnknown");
            }
            if (found is null)
            {
                await ReleaseAsync(claim);
                throw new StudioException(502, "NotCompleted", "The studio did not complete the request and nothing was changed; it is safe to try again.", ex);
            }
            await SaveStateAsync(claim, StudioClaim.Done, JsonSerializer.Serialize(found, StudioJson.Options));
            return found;
        }
        catch (OperationCanceledException)
        {
            await SaveStateAsync(claim, StudioClaim.Unknown, null);   // the budget ran out mid-write: unknown, settled by the next request
            throw;
        }
        catch (Exception)
        {
            await ReleaseAsync(claim);                                 // refused before any change: free the claim
            throw;
        }
    }

    /// <summary>Drop a finished claim so the same thing can be done again (a cancelled booking can be booked again).</summary>
    public async Task ForgetAsync(string key)
    {
        var row = await _db.StudioClaims.FirstOrDefaultAsync(c => c.Key == key);
        if (row is null) return;
        _db.StudioClaims.Remove(row);
        try { await _db.SaveChangesAsync(); }
        catch (DbUpdateException) { _db.Entry(row).State = EntityState.Detached; }
    }

    public async Task<T?> ReadAsync<T>(string key, CancellationToken ct) where T : class
    {
        var row = await _db.StudioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
        return row?.State == StudioClaim.Done && row.ResultJson is not null ? JsonSerializer.Deserialize<T>(row.ResultJson, StudioJson.Options) : null;
    }

    private async Task SaveStateAsync(StudioClaim claim, string state, string? json)
    {
        claim.State = state;
        claim.ResultJson = json ?? claim.ResultJson;
        claim.UpdatedUtc = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task ReleaseAsync(StudioClaim claim)
    {
        try
        {
            if (_db.Entry(claim).State == EntityState.Detached) _db.StudioClaims.Attach(claim);
            _db.StudioClaims.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateException)
        {
            _db.Entry(claim).State = EntityState.Detached;
        }
    }
}

public static class StudioJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
}

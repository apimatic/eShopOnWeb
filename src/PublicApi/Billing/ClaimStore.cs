using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.Billing;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record ClaimOutcome<T>(int Status, T Value);

/// <summary>
/// claim -> Maxio call -> record the result on the claim. The store's primary key refuses the second
/// concurrent request; that request waits for the first to settle and answers with the first one's result.
/// </summary>
public class ClaimStore
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);
    private readonly CatalogContext _db;
    private readonly ILogger<ClaimStore> _logger;

    public ClaimStore(CatalogContext db, ILogger<ClaimStore> logger)
    {
        _db = db;
        _logger = logger;
    }

    /// <param name="ttl">When set, a settled claim older than this no longer replays (the caller may legitimately repeat the action).</param>
    public async Task<ClaimOutcome<T>> RunAsync<T>(string key, Func<Task<ClaimOutcome<T>>> work, TimeSpan? ttl, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (ttl is not null)
            {
                var cutoff = DateTime.UtcNow - ttl.Value;
                var expired = await _db.BillingClaims
                    .Where(c => c.ClaimKey == key && c.Status == ClaimStatus.Done && c.CreatedAtUtc < cutoff)
                    .ToListAsync(ct);
                if (expired.Count > 0)
                {
                    _db.BillingClaims.RemoveRange(expired);
                    try { await _db.SaveChangesAsync(ct); }
                    catch (Exception ex) when (IsDuplicateKey(ex)) { _db.ChangeTracker.Clear(); }
                }
            }

            var claim = new BillingClaim { ClaimKey = key, Status = ClaimStatus.Pending, CreatedAtUtc = DateTime.UtcNow };
            _db.BillingClaims.Add(claim);
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (IsDuplicateKey(ex))
            {
                _db.ChangeTracker.Clear();
                var settled = await WaitForSettledAsync<T>(key, ct);
                if (settled is not null) return settled;
                continue; // the first request was refused and released its claim: take it ourselves
            }

            try
            {
                var outcome = await work();
                await Update(key, ClaimStatus.Done, outcome.Status, JsonSerializer.Serialize(outcome.Value));
                return outcome;
            }
            catch
            {
                // refused or failed: release so a repeat can try again
                await Release(key);
                throw;
            }
        }
    }

    /// <summary>The store refused a second row with the same key (the relational provider raises DbUpdateException, the in-memory one ArgumentException).</summary>
    public static bool IsDuplicateKey(Exception ex) => ex is DbUpdateException or ArgumentException;

    private async Task Update(string key, string status, int resultStatus, string json)
    {
        var row = await _db.BillingClaims.FirstAsync(c => c.ClaimKey == key);
        row.Status = status;
        row.ResultStatus = resultStatus;
        row.ResultJson = json;
        await _db.SaveChangesAsync();
    }

    private async Task Release(string key)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.BillingClaims.FirstOrDefaultAsync(c => c.ClaimKey == key && c.Status == ClaimStatus.Pending);
        if (row is null) return;
        _db.BillingClaims.Remove(row);
        await _db.SaveChangesAsync();
    }

    private async Task<ClaimOutcome<T>?> WaitForSettledAsync<T>(string key, CancellationToken ct)
    {
        while (true)
        {
            var row = await _db.BillingClaims.AsNoTracking().FirstOrDefaultAsync(c => c.ClaimKey == key, ct);
            if (row is null) return null;
            if (row.Status == ClaimStatus.Done && row.ResultJson is not null)
            {
                _logger.LogInformation("Claim {Key} replayed from the first request", key);
                return new ClaimOutcome<T>(row.ResultStatus, JsonSerializer.Deserialize<T>(row.ResultJson)!);
            }
            try
            {
                await Task.Delay(PollInterval, ct);
            }
            catch (OperationCanceledException)
            {
                throw new BillingException(409, "The same request is still in progress; try again shortly.");
            }
        }
    }
}

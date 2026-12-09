using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Durable claim: two identical requests become one billing write, both callers get the same success.
/// Order: claim -> Maxio call -> record the result on the claim.
/// </summary>
public class MaxioClaimStore
{
    /// <summary>Budget for one write (all its Maxio calls); a claim open longer is abandoned.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);
    /// <summary>How long a finished claim keeps answering identical requests.</summary>
    public static readonly TimeSpan DoneRetention = TimeSpan.FromSeconds(120);

    private readonly CatalogContext _db;

    public MaxioClaimStore(CatalogContext db)
    {
        _db = db;
    }

    /// <param name="key">Shared by identical requests.</param>
    /// <param name="work">The write; receives the claim reference and a token bound to the budget (never the caller's abort token).</param>
    /// <param name="settle">Re-reads Maxio for what the write may already have done; null when nothing is there.</param>
    public async Task<T> RunAsync<T>(string key, Func<Guid, CancellationToken, Task<T>> work,
        Func<Guid, CancellationToken, Task<T?>> settle) where T : class
    {
        var deadline = DateTimeOffset.UtcNow + Budget;
        while (true)
        {
            var claim = new MaxioClaim { Key = key, ClaimId = Guid.NewGuid(), State = MaxioClaim.InFlight, TakenAt = DateTimeOffset.UtcNow };
            var claimed = false;
            if (await _db.MaxioClaims.AsNoTracking().AnyAsync(c => c.Key == key))
            {
                // refused up front
            }
            else
            {
                _db.MaxioClaims.Add(claim);
                try
                {
                    await _db.SaveChangesAsync(CancellationToken.None);
                    claimed = true;
                }
                catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
                {
                    _db.Entry(claim).State = EntityState.Detached; // someone else holds the key
                }
            }

            if (claimed) return await ExecuteAsync(claim, work, settle);

            var existing = await _db.MaxioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key);
            if (existing == null) continue; // released meanwhile: try again as the first caller

            if (existing.State == MaxioClaim.Done)
            {
                if (DateTimeOffset.UtcNow - existing.CompletedAt < DoneRetention && existing.ResultJson != null)
                    return JsonSerializer.Deserialize<T>(existing.ResultJson)!;
                await TryDeleteAsync(key, existing.ClaimId); // a fresh intent
                continue;
            }

            if (DateTimeOffset.UtcNow - existing.TakenAt > Budget)
            {
                // abandoned: settle it from Maxio by the claim's reference
                var found = await WithBudget(ct => settle(existing.ClaimId, ct));
                if (found != null)
                {
                    await CompleteAsync(key, existing.ClaimId, found);
                    return found;
                }
                await TryDeleteAsync(key, existing.ClaimId);
                continue;
            }

            if (DateTimeOffset.UtcNow > deadline)
                throw new BillingException(503, "The same request is still being processed; try again shortly.");
            await Task.Delay(250);
        }
    }

    private async Task<T> ExecuteAsync<T>(MaxioClaim claim, Func<Guid, CancellationToken, Task<T>> work,
        Func<Guid, CancellationToken, Task<T?>> settle) where T : class
    {
        try
        {
            var result = await WithBudget(ct => work(claim.ClaimId, ct));
            await CompleteAsync(claim.Key, claim.ClaimId, result);
            return result;
        }
        catch (BillingException ex) when (ex.StatusCode < 500)
        {
            await TryDeleteAsync(claim.Key, claim.ClaimId); // refused: free the key
            throw;
        }
        catch (BillingException ex) // outcome unknown (timeout / connection / 5xx): settle by re-reading
        {
            T? found = null;
            try { found = await WithBudget(ct => settle(claim.ClaimId, ct)); } catch (Exception) { /* still unknown */ }
            if (found != null)
            {
                await CompleteAsync(claim.Key, claim.ClaimId, found);
                return found;
            }
            await TryDeleteAsync(claim.Key, claim.ClaimId);
            throw new BillingException(ex.StatusCode, ex.Message, ex);
        }
        catch
        {
            await TryDeleteAsync(claim.Key, claim.ClaimId);
            throw;
        }
    }

    private static async Task<T> WithBudget<T>(Func<CancellationToken, Task<T>> call)
    {
        using var cts = new CancellationTokenSource(Budget);
        return await call(cts.Token);
    }

    private async Task CompleteAsync<T>(string key, Guid claimId, T result)
    {
        var row = await _db.MaxioClaims.FirstOrDefaultAsync(c => c.Key == key && c.ClaimId == claimId);
        if (row == null) return;
        row.State = MaxioClaim.Done;
        row.CompletedAt = DateTimeOffset.UtcNow;
        row.ResultJson = JsonSerializer.Serialize(result);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task TryDeleteAsync(string key, Guid claimId)
    {
        try
        {
            var row = await _db.MaxioClaims.FirstOrDefaultAsync(c => c.Key == key && c.ClaimId == claimId);
            if (row == null) return;
            _db.MaxioClaims.Remove(row);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateConcurrencyException)
        {
            // someone else already took it over
        }
    }
}

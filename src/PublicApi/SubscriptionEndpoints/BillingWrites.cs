using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class BillingWrites(AppIdentityDbContext db, ILogger<BillingWrites> logger)
{
    // A response may be lost and the write still invisible during the immediate re-read.
    // Later account reads can complete pending claims without sending another write.
    public async Task ConfirmPendingAsync(Dictionary<string, int> confirmed, CancellationToken ct)
    {
        var keys = confirmed.Keys.ToArray();
        var pending = await db.BillingClaims
            .Where(c => c.ProviderId == null && keys.Contains(c.Key))
            .ToListAsync(ct);
        if (pending.Count == 0)
            return;
        foreach (var claim in pending)
            claim.ProviderId = confirmed[claim.Key];
        await db.SaveChangesAsync(ct);
    }

    public async Task<(T Value, bool Created)> CreateOnceAsync<T>(
        string key, Func<CancellationToken, Task<T>> create,
        Func<CancellationToken, Task<T?>> find, Func<T, int> getId, CancellationToken ct) where T : class
    {
        var claim = await TryClaimAsync(key, ct);
        if (claim is null)
        {
            // The first writer may have finished since our initial provider read.
            var existing = await find(ct);
            if (existing is null)
                throw new BillingPendingException();
            return (existing, false);
        }

        T value;
        try
        {
            value = await create(ct);
        }
        catch (ApiException ex) when ((int)ex.StatusCode is >= 400 and < 500 && ex.StatusCode != HttpStatusCode.RequestTimeout)
        {
            // A definitive rejection allows a corrected request to take the claim.
            db.Remove(claim);
            await db.SaveChangesAsync(CancellationToken.None);
            if (ex.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity &&
                await find(ct) is { } existing)
                return (existing, false);
            throw;
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException or InvalidBillingResponseException)
        {
            // The provider might have committed even if the caller disconnected.
            // Never replay the POST. A pending key blocks it until the provider confirms.
            logger.LogWarning("Billing write outcome uncertain ({Kind}, {Status}). Reconciling.",
                ex.GetType().Name, (ex as ApiException)?.StatusCode);
            using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            value = await find(recovery.Token) ?? throw new BillingPendingException();
        }

        claim.ProviderId = getId(value);
        await db.SaveChangesAsync(CancellationToken.None);
        logger.LogInformation("Confirmed billing write for {Resource}", typeof(T).Name);
        return (value, true);
    }

    private async Task<BillingClaim?> TryClaimAsync(string key, CancellationToken ct)
    {
        var claim = new BillingClaim { Key = key };
        db.BillingClaims.Add(claim);
        try
        {
            await db.SaveChangesAsync(ct);
            return claim;
        }
        catch (Exception ex) when (ex is DbUpdateException || ex is ArgumentException && db.Database.IsInMemory())
        {
            // SQL and the in-memory store report duplicate primary keys differently.
            // Only treat the failure as a duplicate when the winning row exists.
            db.Entry(claim).State = EntityState.Detached;
            if (await db.BillingClaims.AnyAsync(x => x.Key == key, ct))
                return null;
            throw;
        }
    }
}

internal sealed class BillingPendingException : Exception;
internal sealed class InvalidBillingResponseException : Exception;

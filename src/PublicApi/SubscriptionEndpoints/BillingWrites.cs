using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class BillingPendingException : Exception;

internal sealed class BillingWrites(AppIdentityDbContext db, ILogger<BillingWrites> logger)
{
    public async Task<T> EnsureAsync<T>(string key, Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> create, Func<T, int> providerId, CancellationToken ct) where T : class
    {
        var existing = await find(ct);
        if (existing != null)
        {
            // A previous response may have been lost before the provider exposed the new record.
            var pending = await db.BillingClaims.SingleOrDefaultAsync(c => c.Id == key && c.ProviderId == null, ct);
            if (pending != null)
            {
                pending.ProviderId = providerId(existing);
                await db.SaveChangesAsync(ct);
            }
            return existing;
        }

        var claim = new BillingClaim { Id = key };
        if (!await TryClaimAsync(claim, ct))
        {
            // Allow a concurrent winner to finish. A stale or uncertain claim never authorizes another POST.
            for (var attempt = 1; attempt <= 3; attempt++)
            {
                await Task.Delay(200 * attempt, ct);
                existing = await find(ct);
                if (existing != null)
                    return existing;
            }
            throw new BillingPendingException();
        }

        T result;
        try
        {
            result = await create(ct);
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException or InvalidBillingResponseException)
        {
            // The caller may have disconnected after acceptance. Give recovery its own bounded window.
            using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            if (IsRefusal(ex))
            {
                db.BillingClaims.Remove(claim);
                await db.SaveChangesAsync(recovery.Token);
                if (ex is ApiException { StatusCode: HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity })
                {
                    existing = await find(recovery.Token);
                    if (existing != null)
                        return existing;
                }
                throw;
            }

            logger.LogWarning("Unconfirmed billing write ({Failure}). Checking provider state", ex.GetType().Name);
            existing = await find(recovery.Token);
            if (existing == null)
                throw new BillingPendingException();

            logger.LogInformation("Confirmed billing write from provider state");
            claim.ProviderId = providerId(existing);
            await db.SaveChangesAsync(recovery.Token);
            return existing;
        }

        claim.ProviderId = providerId(result);
        await db.SaveChangesAsync(ct);
        return result;
    }

    private static bool IsRefusal(Exception ex) =>
        ex is AuthSchemeException ||
        ex is ApiException api && (int)api.StatusCode is >= 400 and < 500 and not 408;

    private async Task<bool> TryClaimAsync(BillingClaim claim, CancellationToken ct)
    {
        db.BillingClaims.Add(claim);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException || (ex is ArgumentException && db.Database.IsInMemory()))
        {
            // EF's in-memory store raises ArgumentException on a duplicate primary key.
            // Only treat the failure as a collision when the store confirms the competing claim.
            db.Entry(claim).State = EntityState.Detached;
            if (await db.BillingClaims.AnyAsync(c => c.Id == claim.Id, ct))
                return false;
            throw;
        }
    }
}

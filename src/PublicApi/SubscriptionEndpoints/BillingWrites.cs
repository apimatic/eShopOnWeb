using System;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class BillingPendingException : Exception;
internal sealed class InvalidBillingResponseException : Exception;

internal sealed class BillingWrites(AppIdentityDbContext db, IOptions<MaxioSettings> settings,
    ILogger<BillingWrites> logger)
{
    // A crashed writer can be replaced only after its request budget has elapsed
    // and a fresh provider read still finds no result.
    private static readonly TimeSpan ClaimLifetime = TimeSpan.FromMinutes(10);

    public async Task<T> EnsureAsync<T>(string reference, Func<CancellationToken, Task<T?>> read,
        Func<CancellationToken, Task<T>> create, Func<T, int> getId, CancellationToken ct) where T : class
    {
        var site = string.IsNullOrWhiteSpace(settings.Value.BaseUrl) ? settings.Value.Subdomain : settings.Value.BaseUrl;
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{site}/{reference}")));
        var claim = await db.BillingClaims.FindAsync([key], ct);
        var existing = await read(ct);
        if (existing != null)
        {
            if (claim is { ProviderId: null })
                await CompleteAsync(claim, getId(existing), ct);
            return existing;
        }

        if (claim?.ProviderId != null)
            throw new InvalidBillingResponseException();

        claim = await TryClaimAsync(key, claim, ct);
        if (claim == null)
        {
            // A concurrent request owns the write. Allow it time to become visible.
            for (var attempt = 0; attempt < 3; attempt++)
            {
                await Task.Delay(200 << attempt, ct);
                if (await read(ct) is { } result)
                    return result;
            }
            throw new BillingPendingException();
        }

        T created;
        try
        {
            created = await create(ct);
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException or InvalidBillingResponseException)
        {
            var status = (ex as ApiException)?.StatusCode;
            logger.LogWarning("Billing write {Claim} returned {Failure} ({Status}). Checking provider state.",
                key, ex.GetType().Name, status);

            // Even if the caller disconnected, settle the write independently.
            using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var refused = status is >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError
                and not HttpStatusCode.RequestTimeout;
            if (refused || ex is AuthSchemeException)
            {
                db.BillingClaims.Remove(claim);
                await db.SaveChangesAsync(recovery.Token);
                if (status is HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity
                    && await read(recovery.Token) is { } concurrent)
                    return concurrent;
                throw;
            }

            var recovered = await read(recovery.Token);
            if (recovered == null)
                throw new BillingPendingException();

            await CompleteAsync(claim, getId(recovered), recovery.Token);
            return recovered;
        }

        await CompleteAsync(claim, getId(created), ct);
        return created;
    }

    private async Task<BillingClaim?> TryClaimAsync(string key, BillingClaim? claim, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        if (claim == null)
        {
            claim = new BillingClaim { Id = key, ClaimedAt = now };
            db.BillingClaims.Add(claim);
        }
        else
        {
            if (now - claim.ClaimedAt < ClaimLifetime)
                return null;
            claim.ClaimedAt = now;
        }

        try
        {
            await db.SaveChangesAsync(ct);
            return claim;
        }
        catch (Exception ex) when (ex is DbUpdateException || (ex is ArgumentException && db.Database.IsInMemory()))
        {
            db.Entry(claim).State = EntityState.Detached;
            // Only a competing claim explains a duplicate. Don't suppress other storage failures.
            if (!await db.BillingClaims.AsNoTracking().AnyAsync(x => x.Id == key, ct))
                throw;
            return null;
        }
    }

    private Task CompleteAsync(BillingClaim claim, int providerId, CancellationToken ct)
    {
        claim.ProviderId = providerId;
        return db.SaveChangesAsync(ct);
    }
}

using System;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public sealed class BillingWrites(AppIdentityDbContext db, IOptions<MaxioSettings> settings,
    ILogger<BillingWrites> logger)
{
    // Select the site as well as the resource so a site change cannot reuse another site's claim.
    public async Task<T> EnsureAsync<T>(string reference, Func<CancellationToken, Task<T?>> lookup,
        Func<CancellationToken, Task<T>> create, Func<T, int> id, CancellationToken ct) where T : class
    {
        var site = string.IsNullOrWhiteSpace(settings.Value.BaseUrl)
            ? settings.Value.Subdomain : settings.Value.BaseUrl;
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{site}\n{reference}")));
        var existing = await lookup(ct);
        if (existing != null)
        {
            // A previous POST may have succeeded after we lost its response.
            var pending = await db.BillingClaims.SingleOrDefaultAsync(c => c.Id == key && c.ProviderId == null, ct);
            if (pending != null)
                await ConfirmAsync(pending, id(existing), ct);
            return existing;
        }

        var claim = new BillingClaim { Id = key };
        if (!await TryClaimAsync(claim, ct))
        {
            // A simultaneous request may have completed while our first lookup was in flight.
            return await lookup(ct) ?? throw new BillingPendingException();
        }

        T result;
        try
        {
            result = await create(ct);
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException or InvalidBillingResponseException)
        {
            using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            if (ex is AuthSchemeException || ex is ApiException { StatusCode: >= HttpStatusCode.BadRequest
                and < HttpStatusCode.InternalServerError and not HttpStatusCode.RequestTimeout })
            {
                db.BillingClaims.Remove(claim);
                await db.SaveChangesAsync(recovery.Token);
                if (ex is ApiException { StatusCode: HttpStatusCode.UnprocessableEntity or HttpStatusCode.Conflict }
                    && await lookup(recovery.Token) is { } duplicate)
                    return duplicate;
                throw;
            }

            // Never resend an ambiguous write, even when the caller has disconnected.
            logger.LogWarning("Reconciling {Resource} after {Failure}", typeof(T).Name, ex.GetType().Name);
            var recovered = await lookup(recovery.Token) ?? throw new BillingPendingException();
            await ConfirmAsync(claim, id(recovered), recovery.Token);
            return recovered;
        }

        await ConfirmAsync(claim, id(result), ct);
        return result;
    }

    private async Task<bool> TryClaimAsync(BillingClaim claim, CancellationToken ct)
    {
        db.BillingClaims.Add(claim);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
        {
            db.Entry(claim).State = EntityState.Detached;
            return false;
        }
        catch (ArgumentException) when (db.Database.IsInMemory())
        {
            db.Entry(claim).State = EntityState.Detached;
            return false;
        }
    }

    private Task ConfirmAsync(BillingClaim claim, int id, CancellationToken ct)
    {
        claim.ProviderId = id;
        return db.SaveChangesAsync(ct);
    }
}

internal sealed class BillingPendingException : Exception;
internal sealed class InvalidBillingResponseException : Exception;

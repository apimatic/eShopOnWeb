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

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class BillingWrites(AppIdentityDbContext db, IOptions<MaxioSettings> options,
    ILogger<BillingWrites> logger)
{
    internal static string Digest(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    public async Task<(T Value, bool Created)> EnsureAsync<T>(string userId, string reference,
        Func<Task<T?>> lookup, Func<Task<T>> create, Func<T, int> providerId, CancellationToken ct)
        where T : class
    {
        var settings = options.Value;
        var site = string.IsNullOrEmpty(settings.BaseUrl) ? settings.Subdomain : settings.BaseUrl;
        var key = Digest($"{site}/{reference}");
        var existing = await lookup();
        if (existing != null)
        {
            // A previous worker may have stopped between the provider commit and our save.
            var pending = await db.BillingClaims.FindAsync(new object[] { key }, ct);
            if (pending is { ProviderId: null })
            {
                pending.ProviderId = providerId(existing);
                await db.SaveChangesAsync(ct);
            }
            return (existing, false);
        }

        var claim = new BillingClaim { Id = key, UserId = userId, Reference = reference };
        if (!await TryClaimAsync(claim, ct))
        {
            // Give an in-flight request a chance to finish. Never resend an unconfirmed write.
            for (var attempt = 1; attempt <= 3; attempt++)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200 * attempt), ct);
                var result = await lookup();
                if (result != null)
                    return (result, false);
            }
            throw new BillingPendingException();
        }

        T value;
        try
        {
            value = await create();
        }
        catch (ApiException ex) when ((int)ex.StatusCode is >= 400 and < 500 && ex.StatusCode != HttpStatusCode.RequestTimeout)
        {
            db.BillingClaims.Remove(claim);
            await db.SaveChangesAsync(ct);
            if (ex.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity)
            {
                var result = await lookup();
                if (result != null)
                    return (result, false);
            }
            throw;
        }
        catch (Exception ex) when (ex is SdkException or BillingResponseException)
        {
            logger.LogWarning("Reconciling uncertain billing write {ClaimId} after {Failure} ({Status})",
                key, ex.GetType().Name, (ex as ApiException)?.StatusCode);
            value = await lookup() ?? throw new BillingPendingException();
        }

        claim.ProviderId = providerId(value);
        await db.SaveChangesAsync(ct);
        logger.LogInformation("Confirmed billing write {ClaimId}", key);
        return (value, true);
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
}

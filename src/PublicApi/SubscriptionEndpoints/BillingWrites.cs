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

public sealed class BillingWrites(AppIdentityDbContext db, IOptions<MaxioSettings> settings, ILogger<BillingWrites> log)
{
    // Each write has its own durable reservation. Never hold a DB transaction during a network call.
    public async Task<(T Value, bool Created)> EnsureAsync<T>(
        string userId, string? productHandle, Func<CancellationToken, Task<T?>> lookup,
        Func<string, CancellationToken, Task<T>> create, Func<T, int> providerId, CancellationToken ct) where T : class
    {
        var site = string.IsNullOrEmpty(settings.Value.BaseUrl) ? settings.Value.Subdomain : settings.Value.BaseUrl;
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{site}\0{userId}\0{productHandle}")));
        var existing = await lookup(ct);
        if (existing != null)
        {
            // Also completes a reservation left pending by a process restart.
            var pending = await db.BillingClaims.FindAsync([key], ct);
            if (pending is { ProviderId: null })
            {
                pending.ProviderId = providerId(existing);
                await db.SaveChangesAsync(ct);
            }
            return (existing, false);
        }

        var claim = new BillingClaim { Id = key, UserId = userId, ProductHandle = productHandle };
        if (!await TryClaimAsync(claim, ct))
        {
            // The winning request may still be on the wire. Wait briefly for its result.
            for (var i = 0; i < 4; i++)
            {
                await Task.Delay(150 << i, ct);
                if (await lookup(ct) is { } winner)
                    return (winner, false);
            }
            throw new BillingPending();
        }

        T value;
        try
        {
            value = await create(key, ct);
        }
        catch (ApiException ex) when (IsRefusal(ex.StatusCode))
        {
            db.BillingClaims.Remove(claim);
            await db.SaveChangesAsync(CancellationToken.None);
            if ((ex.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity) &&
                await lookup(ct) is { } winner)
                return (winner, false);
            throw;
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException or BillingProblem)
        {
            log.LogWarning("Reconciling uncertain {Operation} after {Failure} ({Status})",
                productHandle == null ? "CreateCustomer" : "CreateSubscription",
                ex.GetType().Name, (ex as ApiException)?.StatusCode);

            // A disconnected shopper must not cancel the check for a committed write.
            using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                value = await lookup(recovery.Token) ?? throw new BillingPending();
            }
            catch (Exception readError) when (readError is SdkException or OperationCanceledException or BillingProblem)
            {
                throw new BillingPending();
            }
        }

        claim.ProviderId = providerId(value);
        await db.SaveChangesAsync(CancellationToken.None);
        return (value, true);
    }

    private static bool IsRefusal(HttpStatusCode status) =>
        (int)status is >= 400 and < 500 && status != HttpStatusCode.RequestTimeout;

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
            if (!await db.BillingClaims.AnyAsync(c => c.Id == claim.Id, ct))
                throw;
            return false;
        }
    }
}

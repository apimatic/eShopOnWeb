using System;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class BillingClaims(AppIdentityDbContext db, MaxioSettings settings, ILogger<BillingClaims> logger)
{
    public string Site { get; } = Hash(string.IsNullOrWhiteSpace(settings.BaseUrl)
        ? settings.Subdomain.ToLowerInvariant()
        : settings.BaseUrl.TrimEnd('/'));

    public static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    public async Task<T> CreateOnceAsync<T>(string customerReference, string reference,
        Func<CancellationToken, Task<T?>> lookup, Func<CancellationToken, Task<T>> create,
        Func<T, int> getId, CancellationToken ct) where T : class
    {
        // The remote read also covers missing claims, including an empty local database.
        var existing = await lookup(ct);
        if (existing != null)
            return existing;

        var claim = new BillingClaim
        {
            Site = Site, Reference = reference, CustomerReference = customerReference, ClaimedAt = DateTimeOffset.UtcNow
        };
        if (!await TryClaimAsync(claim, ct))
            return await lookup(ct) ?? throw BillingProblem.Pending();

        T result;
        try
        {
            result = await create(ct);
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException or BillingProblem)
        {
            logger.LogWarning("Billing write returned {Type} with status {Status}. Checking outcome.",
                ex.GetType().Name, (ex as ApiException)?.StatusCode);
            using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            if (ex is ApiException { StatusCode: >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError }
                and not ApiException { StatusCode: HttpStatusCode.RequestTimeout })
            {
                db.Remove(claim);
                await db.SaveChangesAsync(recovery.Token);
                if (ex is ApiException<CreateCustomerError> customer && customer.Error.TryGetCustomerErrorResponseModel(out _) ||
                    ex is ApiException<CreateSubscriptionError> subscription && subscription.Error.TryGetErrorListResponseModel(out _))
                    throw new BillingProblem(422, "Billing declined enrollment. Check your account and plan.");
                throw;
            }

            // A disconnected caller must not cancel verification of a potentially committed write.
            // Leave the claim pending for the background check if Maxio is still unreachable.
            result = await lookup(recovery.Token) ?? throw BillingProblem.Pending();
            claim.ProviderId = getId(result);
            await db.SaveChangesAsync(recovery.Token);
            return result;
        }

        claim.ProviderId = getId(result);
        await db.SaveChangesAsync(ct);
        return result;
    }

    private async Task<bool> TryClaimAsync(BillingClaim claim, CancellationToken ct)
    {
        db.Add(claim);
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
            // EF InMemory enforces primary keys via Dictionary.Add.
            db.Entry(claim).State = EntityState.Detached;
            if (!await db.BillingClaims.AnyAsync(c => c.Site == Site && c.Reference == claim.Reference, ct))
                throw;
            return false;
        }
    }
}

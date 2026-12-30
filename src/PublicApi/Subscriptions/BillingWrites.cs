using System;
using System.IO;
using System.Linq;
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

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class BillingPendingException : Exception;

public sealed class BillingWrites(AppIdentityDbContext db, MaxioBilling billing, IOptions<MaxioSettings> options,
    ILogger<BillingWrites> logger)
{
    private readonly string _site = string.IsNullOrWhiteSpace(options.Value.BaseUrl)
        ? options.Value.Subdomain : options.Value.BaseUrl;

    private string ClaimId(string customer, string? plan) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{_site}\n{customer}\n{plan}")));

    public async Task<T> EnsureAsync<T>(string customer, string? plan, Func<Task<T?>> lookup,
        Func<string, Task<T>> create, Func<T, int> providerId, CancellationToken ct) where T : class
    {
        var existing = await lookup();
        if (existing != null)
            return existing;

        var claim = new BillingClaim
        {
            Id = ClaimId(customer, plan),
            CustomerReference = customer,
            ProductHandle = plan,
            CreatedUtc = DateTime.UtcNow
        };
        if (!await TryClaimAsync(claim, ct))
        {
            // Let a concurrent POST finish, then return its authoritative result.
            for (int attempt = 0; attempt < 4; attempt++)
            {
                await Task.Delay(150 << attempt, ct);
                existing = await lookup();
                if (existing != null)
                    return existing;
            }
            throw new BillingPendingException();
        }

        T result;
        try
        {
            result = await create(claim.Id);
        }
        catch (ApiException ex) when ((int)ex.StatusCode is >= 400 and < 500 &&
                                      ex.StatusCode != HttpStatusCode.RequestTimeout)
        {
            // A reference conflict can mean an earlier request already succeeded.
            db.BillingClaims.Remove(claim);
            await db.SaveChangesAsync(ct);
            if (ex.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity &&
                await lookup() is { } recovered)
                return recovered;
            throw;
        }
        catch (Exception ex) when (ex is SdkException or InvalidDataException or OperationCanceledException)
        {
            // The committed pending claim also covers disconnects and process restarts.
            logger.LogWarning("Reconciling Maxio write after {Reason}", ex.GetType().Name);
            ct.ThrowIfCancellationRequested();
            result = await lookup() ?? throw new BillingPendingException();
        }

        claim.ProviderId = providerId(result);
        await db.SaveChangesAsync(ct);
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
        catch (Exception ex) when (ex is DbUpdateException || ex is ArgumentException && db.Database.IsInMemory())
        {
            // Verify that another request holds this exact key before treating a save error as a duplicate.
            db.Entry(claim).State = EntityState.Detached;
            if (!await db.BillingClaims.AnyAsync(c => c.Id == claim.Id, ct))
                throw;
            return false;
        }
    }

    // Only inspect claims older than the entire request deadline. Never replay a POST here.
    public async Task ReconcileAsync(CancellationToken ct)
    {
        var cutoff = DateTime.UtcNow.AddMinutes(-1);
        var pending = await db.BillingClaims.Where(c => c.ProviderId == null && c.CreatedUtc < cutoff)
            .OrderBy(c => c.CreatedUtc).Take(50).ToListAsync(ct);

        foreach (var claim in pending)
        {
            if (claim.Id != ClaimId(claim.CustomerReference, claim.ProductHandle))
                continue;
            try
            {
                var customer = await billing.FindCustomerAsync(claim.CustomerReference, ct);
                if (claim.ProductHandle == null)
                    claim.ProviderId = customer?.Id;
                else if (customer != null)
                    claim.ProviderId = (await billing.FindEnrollmentAsync(customer.Id, claim.ProductHandle, ct))?.Id;

                // Expire only after a successful read still shows no result.
                if (claim.ProviderId == null && claim.CreatedUtc < DateTime.UtcNow.AddMinutes(-10))
                    db.BillingClaims.Remove(claim);
                await db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (ex is SdkException or InvalidDataException or DbUpdateConcurrencyException or BillingPendingException)
            {
                db.Entry(claim).State = EntityState.Detached;
                logger.LogWarning("Billing reconciliation deferred after {Reason}", ex.GetType().Name);
            }
        }
    }
}

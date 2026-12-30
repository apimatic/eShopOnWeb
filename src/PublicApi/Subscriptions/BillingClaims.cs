using System;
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

internal sealed class BillingClaims(AppIdentityDbContext db, IOptions<MaxioSettings> options,
    ILogger<BillingClaims> logger)
{
    private readonly string _site = Hash(string.IsNullOrWhiteSpace(options.Value.BaseUrl)
        ? options.Value.Subdomain.ToLowerInvariant() : options.Value.BaseUrl.TrimEnd('/'));

    private static string Hash(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    public IQueryable<BillingClaim> Pending => db.BillingClaims.Where(c => c.Site == _site && c.ProviderId == null);

    public async Task<T> GetOrCreateAsync<T>(string customerReference, string? handle,
        Func<Task<T?>> lookup, Func<string, Task<T>> create, Func<T, int> providerId,
        CancellationToken ct) where T : class
    {
        var existing = await lookup();
        if (existing != null) return existing;

        var claim = new BillingClaim
        {
            Id = Hash($"{_site}\n{customerReference}\n{handle}"),
            Site = _site,
            CustomerReference = customerReference,
            ProductHandle = handle,
            NextCheck = DateTimeOffset.UtcNow.AddMinutes(1)
        };

        if (!await TryReserveAsync(claim, ct))
        {
            // A concurrent request can finish while this request is waiting for the key.
            return await lookup() ?? throw new BillingPendingException();
        }

        T result;
        try
        {
            result = await create(claim.Id);
        }
        catch (ApiException e) when ((int)e.StatusCode is >= 400 and < 500
                                      && e.StatusCode != HttpStatusCode.RequestTimeout)
        {
            db.BillingClaims.Remove(claim);
            await db.SaveChangesAsync(ct);
            // Another client may already have created the same reference.
            if (e.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity)
            {
                var found = await lookup();
                if (found != null) return found;
            }
            throw;
        }
        catch (Exception e) when (e is SdkException or InvalidBillingResponseException)
        {
            // A lost or unreadable response can follow a successful charge. Never resend.
            logger.LogWarning("Billing write returned {Failure} with provider status {Status}. Reconciling against Maxio.",
                e.GetType().Name, (int?)(e as ApiException)?.StatusCode);
            var found = await lookup();
            if (found == null) throw new BillingPendingException();
            result = found;
        }

        claim.ProviderId = providerId(result);
        await db.SaveChangesAsync(ct);
        return result;
    }

    private async Task<bool> TryReserveAsync(BillingClaim claim, CancellationToken ct)
    {
        db.BillingClaims.Add(claim);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception e) when (e is DbUpdateException or ArgumentException)
        {
            // SQL Server wraps key violations. EF InMemory rejects duplicate keys directly.
            db.Entry(claim).State = EntityState.Detached;
            if (await db.BillingClaims.AnyAsync(c => c.Id == claim.Id, ct)) return false;
            throw;
        }
    }
}

internal sealed class BillingPendingException : Exception;
internal sealed class InvalidBillingResponseException : Exception;

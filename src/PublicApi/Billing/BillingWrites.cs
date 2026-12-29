using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed class BillingWrites(CatalogContext db, MaxioBilling billing, IOptions<MaxioSettings> settings,
    ILogger<BillingWrites> logger)
{
    private static readonly TimeSpan ConfirmationWindow = TimeSpan.FromMinutes(15);
    private readonly string _site = Hash(settings.Value.HasOverride
        ? settings.Value.BaseUrl! : settings.Value.Subdomain.ToLowerInvariant());

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    public BillingClaim Claim(string userId, string? handle = null, int? customerId = null) => new()
    {
        Id = Hash($"{_site}\n{userId}\n{handle}"),
        Site = _site, UserId = userId, ProductHandle = handle, CustomerId = customerId
    };

    public async Task<T> EnsureAsync<T>(BillingClaim claim, Func<CancellationToken, Task<T?>> lookup,
        Func<CancellationToken, Task<T>> create, Func<T, int> id, CancellationToken ct) where T : class
    {
        var existing = await lookup(ct);
        if (existing != null) return existing;

        if (!await TryReserveAsync(claim, ct))
        {
            // A concurrent request may have completed between our read and insert.
            return await lookup(ct) ?? throw BillingException.Pending();
        }

        T result;
        try
        {
            result = await create(ct);
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException or BillingException)
        {
            using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var status = (int?)(ex as ApiException)?.StatusCode;
            logger.LogWarning("Billing {Write} returned {Status} ({Failure}). Checking provider state",
                claim.ProductHandle == null ? "customer" : "subscription", status, ex.GetType().Name);

            // A refusal is safe to release. A lost reply or unreadable success may already have billed.
            var refused = ex is AuthSchemeException || status is >= 400 and < 500 and not 408;
            if (refused)
            {
                db.Remove(claim);
                await db.SaveChangesAsync(recovery.Token);
                if (status is 409 or 422 && await lookup(recovery.Token) is { } found) return found;
                throw;
            }

            T? recovered;
            try
            {
                recovered = await lookup(recovery.Token);
            }
            catch (Exception readError) when (readError is SdkException or OperationCanceledException or BillingException)
            {
                // The durable reservation is still pending. The background service will check again.
                throw BillingException.Unconfirmed();
            }
            if (recovered == null) throw BillingException.Unconfirmed();
            await CompleteAsync(claim, id(recovered), recovery.Token);
            return recovered;
        }

        await CompleteAsync(claim, id(result), ct);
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
        catch (Exception ex) when (ex is DbUpdateException || ex is ArgumentException && db.Database.IsInMemory())
        {
            db.Entry(claim).State = EntityState.Detached;
            var prior = await db.BillingClaims.AsNoTracking().SingleOrDefaultAsync(row => row.Id == claim.Id, ct);
            if (prior == null) throw;
            if (prior.ProviderId == null || prior.CreatedAt > DateTimeOffset.UtcNow - ConfirmationWindow)
                return false;

            // After a site reset, a confirmed ID can disappear from Maxio. Only replace an old
            // completed reservation after the live lookup missed, and only if its version still matches.
            db.Entry(claim).State = EntityState.Modified;
            db.Entry(claim).Property(c => c.Version).OriginalValue = prior.Version;
            try
            {
                await db.SaveChangesAsync(ct);
                return true;
            }
            catch (DbUpdateConcurrencyException)
            {
                db.Entry(claim).State = EntityState.Detached;
                return false;
            }
        }
    }

    private async Task CompleteAsync(BillingClaim claim, int providerId, CancellationToken ct)
    {
        claim.ProviderId = providerId;
        claim.Version = Guid.NewGuid();
        await db.SaveChangesAsync(ct);
    }

    // Run outside the originating request so a disconnect or host restart cannot strand a reservation.
    public async Task ReconcileAsync(CancellationToken ct)
    {
        var cutoff = DateTimeOffset.UtcNow.AddMinutes(-1);
        var pending = await db.BillingClaims.Where(c => c.Site == _site && c.ProviderId == null
                && c.CreatedAt < cutoff).OrderBy(c => c.CreatedAt).Take(50).ToListAsync(ct);
        foreach (var claim in pending)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                int? found = claim.ProductHandle == null
                    ? await billing.CustomerAsync(claim.UserId, deadline.Token)
                    : (await billing.SubscriptionsAsync(claim.CustomerId!.Value, deadline.Token))
                        .Subscriptions.FirstOrDefault(s => s.Plan.ProductHandle == claim.ProductHandle)?.Id;

                if (found.HasValue)
                    await CompleteAsync(claim, found.Value, deadline.Token);
                else if (claim.CreatedAt < DateTimeOffset.UtcNow - ConfirmationWindow)
                {
                    db.Remove(claim);
                    await db.SaveChangesAsync(deadline.Token);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                db.Entry(claim).State = EntityState.Detached;
                logger.LogWarning("Billing lookup for reservation {Version} interrupted by {Failure}",
                    claim.Version, ex.GetType().Name);
            }
        }
    }
}

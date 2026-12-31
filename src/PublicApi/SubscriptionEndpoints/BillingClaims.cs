using System;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class BillingClaims(CatalogContext db, BillingSettings settings, ILogger<BillingClaims> logger)
{
    public async Task<(T Value, bool Created)> EnsureAsync<T>(string reference, Func<Task<T?>> lookup,
        Func<Task<T>> create, Func<T, int> providerId, CancellationToken ct) where T : class
    {
        var site = string.IsNullOrWhiteSpace(settings.BaseUrl) ? settings.Subdomain : settings.BaseUrl;
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(site + "/" + reference)));

        // Always read Maxio, including after a database reset or a lost response.
        var current = await lookup();
        if (current != null)
        {
            var prior = await db.BillingClaims.FindAsync([key], ct);
            if (prior is { ProviderId: null })
                await ConfirmAsync(prior, providerId(current), ct);
            return (current, false);
        }

        var claim = new BillingClaim { Id = key };
        if (!await TryClaimAsync(claim, ct))
        {
            // Another request owns the write. Give it a short window to finish.
            for (int attempt = 0; attempt < 3; attempt++)
            {
                await Task.Delay(200 << attempt, ct);
                current = await lookup();
                if (current != null)
                    return (current, false);
            }
            throw Pending();
        }

        T result;
        try
        {
            result = await create();
        }
        catch (ApiException ex) when ((int)ex.StatusCode is >= 400 and < 500 &&
                                      ex.StatusCode != HttpStatusCode.RequestTimeout)
        {
            db.BillingClaims.Remove(claim);
            await db.SaveChangesAsync(ct);
            if ((int)ex.StatusCode is 409 or 422 && await lookup() is { } existing)
                return (existing, false);
            throw;
        }
        catch (Exception ex) when (ex is SdkException or InvalidDataException or OperationCanceledException)
        {
            // The server could have committed. Keep the claim even if the read also fails.
            logger.LogWarning("Billing write outcome uncertain ({Reason}). Checking Maxio.", ex.GetType().Name);
            ct.ThrowIfCancellationRequested();
            result = await lookup() ?? throw Pending();
        }

        await ConfirmAsync(claim, providerId(result), ct);
        return (result, true);
    }

    private async Task<bool> TryClaimAsync(BillingClaim claim, CancellationToken ct)
    {
        db.BillingClaims.Add(claim);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException ||
                                   (ex is ArgumentException && db.Database.IsInMemory()))
        {
            // EF InMemory throws ArgumentException for duplicate keys. Confirm the
            // competing insert before treating either store's failure as a conflict.
            db.Entry(claim).State = EntityState.Detached;
            if (!await db.BillingClaims.AnyAsync(c => c.Id == claim.Id, ct))
                throw;
            return false;
        }
    }

    private async Task ConfirmAsync(BillingClaim claim, int id, CancellationToken ct)
    {
        claim.ProviderId = id;
        await db.SaveChangesAsync(ct);
    }

    private static BillingProblem Pending() =>
        new(409, "Enrollment is awaiting confirmation. Check your subscriptions before trying again.");
}

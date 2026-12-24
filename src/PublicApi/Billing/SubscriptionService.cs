using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed class BillingPending : Exception;

internal sealed class SubscriptionService(AppIdentityDbContext db, MaxioGateway gateway, MaxioSettings settings,
    ILogger<SubscriptionService> logger)
{
    private readonly string _site = Hash(string.IsNullOrWhiteSpace(settings.BaseUrl)
        ? settings.Subdomain!.ToLowerInvariant() : settings.BaseUrl.TrimEnd('/'));

    public Task<List<Plan>> PlansAsync(CancellationToken ct) => gateway.PlansAsync(ct);

    public async Task<List<Enrollment>> MineAsync(string userId, CancellationToken ct)
    {
        var customer = await gateway.FindCustomerAsync(Reference(userId), ct);
        return customer == null ? [] : await gateway.ListSubscriptionsAsync(customer.Id, ct);
    }

    public async Task<(Enrollment Value, bool Created)?> SubscribeAsync(ApplicationUser user, string handle, CancellationToken ct)
    {
        if (!(await PlansAsync(ct)).Any(plan => plan.Handle == handle)) return null;

        var (customer, _) = await EnsureAsync(user.Id, null,
            reference => gateway.FindCustomerAsync(reference, ct),
            reference => gateway.CreateCustomerAsync(user, reference, ct), value => value.Id, ct);
        return await EnsureAsync(user.Id, handle,
            reference => gateway.FindSubscriptionAsync(customer.Id, handle, reference, ct),
            reference => gateway.CreateSubscriptionAsync(customer.Id, handle, reference, ct), value => value.Id, ct);
    }

    // Hash length-delimited inputs so references are stable, opaque and independent of mutable email/price/IDs.
    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    private string Reference(string userId, string? handle = null) =>
        "eshop-" + Hash($"{_site}:{userId.Length}:{userId}:{handle}")[..40];

    private async Task<(T Value, bool Created)> EnsureAsync<T>(string userId, string? handle,
        Func<string, Task<T?>> find, Func<string, Task<T>> create, Func<T, int> id, CancellationToken ct) where T : class
    {
        var key = Reference(userId, handle);
        var existing = await find(key);
        if (existing != null)
        {
            // Maxio may expose a pending subscription before its POST returns the billing date.
            if (await WaitForWriterAsync(key, ct)) existing = await find(key) ?? throw new BillingPending();
            return (existing, false);
        }

        var claim = new BillingClaim
        {
            Reference = key, Site = _site, UserId = userId, ProductHandle = handle,
            // Allow time for an interrupted write to become visible before the sweep
            // can release a reservation. Normal retries still check Maxio immediately.
            CheckAfter = DateTimeOffset.UtcNow.AddMinutes(15)
        };
        if (!await TryClaimAsync(claim, ct))
        {
            await WaitForWriterAsync(key, ct);
            return (await find(key) ?? throw new BillingPending(), false);
        }

        T result;
        try
        {
            result = await create(key);
        }
        catch (ApiException ex) when ((int)ex.StatusCode is >= 400 and < 500 and not 408)
        {
            db.Remove(claim);
            await db.SaveChangesAsync(ct);
            throw;
        }
        catch (Exception ex) when (ex is SdkException or InvalidBillingResponse)
        {
            // An interrupted or unreadable success may already have charged the account.
            // The reserved row also survives cancellation/crashes for the background check.
            logger.LogWarning("Unconfirmed billing write {Operation} ({Status}); checking reference. Trace {TraceId}",
                handle == null ? "customer" : "subscription", (int?)(ex as ApiException)?.StatusCode, Activity.Current?.TraceId);
            result = await find(key) ?? throw new BillingPending();
        }
        claim.ProviderId = id(result);
        await db.SaveChangesAsync(ct);
        return (result, true);
    }

    // Poll the local claim briefly instead of repeatedly calling the billing provider.
    private async Task<bool> WaitForWriterAsync(string key, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 12; attempt++)
        {
            if (!await db.BillingClaims.AnyAsync(c => c.Reference == key && c.ProviderId == null, ct))
                return attempt > 0;
            await Task.Delay(150, ct);
        }
        return true;
    }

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
            db.Entry(claim).State = EntityState.Detached;
            // Only treat a failed insert as contention when a winner actually owns this key.
            if (!await db.BillingClaims.AsNoTracking().AnyAsync(c => c.Reference == claim.Reference, ct)) throw;
            return false;
        }
    }

    public async Task ReconcileAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var claims = await db.BillingClaims.Where(c => c.Site == _site && c.ProviderId == null && c.CheckAfter <= now)
            .OrderBy(c => c.CheckAfter).Take(20).ToListAsync(ct);
        foreach (var claim in claims)
        {
            claim.CheckAfter = now.AddMinutes(5);
            await db.SaveChangesAsync(ct);
            var customer = await gateway.FindCustomerAsync(Reference(claim.UserId), ct);
            if (claim.ProductHandle == null)
            {
                claim.ProviderId = customer?.Id;
            }
            else
            {
                if (customer == null) continue; // Cannot verify subscription ownership.
                claim.ProviderId = (await gateway.FindSubscriptionAsync(customer.Id, claim.ProductHandle, claim.Reference, ct))?.Id;
            }

            // Only a confirmed not-found after the grace period releases an unknown
            // write. Lookup errors leave it reserved. The sweep never enrolls anyone.
            if (claim.ProviderId == null) db.Remove(claim);
            await db.SaveChangesAsync(ct);
            logger.LogInformation("Billing reconciliation: {Outcome}", claim.ProviderId == null ? "not found" : "confirmed");
        }
    }
}

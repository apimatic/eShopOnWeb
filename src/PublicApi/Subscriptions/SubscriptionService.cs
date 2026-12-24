using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class SubscriptionService(MaxioBilling billing, CatalogContext db, MaxioSettings settings,
    ILogger<SubscriptionService> logger)
{
    private static string ShopperReference(ApplicationUser user) => "eshop-" + MaxioSettings.Hash(user.Id);

    public Task<IReadOnlyList<SubscriptionPlan>> PlansAsync(CancellationToken ct) => billing.PlansAsync(ct);

    public async Task<IReadOnlyList<SubscriptionDetails>> MineAsync(ApplicationUser user, CancellationToken ct)
    {
        var reference = ShopperReference(user);
        var customer = await billing.FindCustomerAsync(reference, ct);
        return customer == null ? [] : await billing.ListAsync(customer.Id, reference, ct);
    }

    public async Task<(SubscriptionDetails Subscription, bool Created)> SubscribeAsync(
        ApplicationUser user, string handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle) || !(await PlansAsync(ct)).Any(p => p.Handle == handle))
            throw new BillingException(400, "Choose a planHandle from subscription-plans.");
        if (string.IsNullOrWhiteSpace(user.Email))
            throw new BillingException(422, "Your account needs a billing email address.");

        var reference = ShopperReference(user);
        var customer = await billing.FindCustomerAsync(reference, ct);
        if (customer == null)
        {
            var customerClaim = new BillingClaim
            {
                SiteKey = settings.SiteKey, Reference = reference, CustomerReference = reference
            };
            (customer, _) = await WriteOnceAsync(customerClaim,
                () => billing.CreateCustomerAsync(reference, user.Email, ct),
                () => billing.FindCustomerAsync(reference, ct), c => c.Id, ct);
        }

        var claim = new BillingClaim
        {
            SiteKey = settings.SiteKey, CustomerReference = reference, CustomerId = customer.Id,
            Reference = "eshop-sub-" + MaxioSettings.Hash(reference + ":" + handle), PlanHandle = handle
        };
        var subscriptions = await billing.ListAsync(customer.Id, reference, ct);
        var existing = subscriptions.FirstOrDefault(s => s.PlanHandle == handle);
        if (existing != null)
        {
            logger.LogInformation("Returning existing subscription");
            return (Confirmed(existing), false);
        }

        return await WriteOnceAsync(claim,
            async () => Confirmed(await billing.CreateSubscriptionAsync(claim, ct)),
            () => FindSubscriptionAsync(claim, ct), s => s.Id, ct);
    }

    private static BillingException InProgress() =>
        new(409, "Enrollment is already being processed. Check my-subscriptions.");

    // A provider read can see a provisional subscription while another POST is still in flight.
    private static SubscriptionDetails Confirmed(SubscriptionDetails subscription) =>
        subscription.State == SubscriptionState.Pending.Value ? throw InProgress() : subscription;

    private async Task<SubscriptionDetails?> FindSubscriptionAsync(BillingClaim claim, CancellationToken ct)
    {
        var items = await billing.ListAsync(claim.CustomerId!.Value, claim.CustomerReference, ct);
        var match = items.FirstOrDefault(s => s.Reference == claim.Reference && s.PlanHandle == claim.PlanHandle);
        return match == null ? null : Confirmed(match);
    }

    private async Task<bool> TryClaimAsync(BillingClaim claim, CancellationToken ct)
    {
        db.BillingClaims.Add(claim);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException || (db.Database.IsInMemory() && ex is ArgumentException))
        {
            db.Entry(claim).State = EntityState.Detached;
            if (!await db.BillingClaims.AnyAsync(c => c.SiteKey == claim.SiteKey && c.Reference == claim.Reference, ct))
                throw;
            return false;
        }
    }

    // A missing ProviderId means the outcome is not yet known, including process death mid-request.
    private async Task<(T Result, bool Created)> WriteOnceAsync<T>(BillingClaim claim, Func<Task<T>> write,
        Func<Task<T?>> lookup, Func<T, int> id, CancellationToken ct) where T : class
    {
        if (!await TryClaimAsync(claim, ct))
        {
            logger.LogInformation("Duplicate billing request; checking provider");
            return (await lookup() ?? throw InProgress(), false);
        }

        T result;
        var created = false;
        try
        {
            result = await write();
            created = true;
        }
        catch (ApiException ex) when ((int)ex.StatusCode is >= 400 and < 500 and not 408)
        {
            db.BillingClaims.Remove(claim);
            await db.SaveChangesAsync(ct);
            throw;
        }
        catch (Exception ex) when (ex is SdkException or BillingException or OperationCanceledException)
        {
            logger.LogWarning("Unknown outcome of {Write}; reconciling by reference ({Reason})",
                claim.CustomerId == null ? "customer creation" : "enrollment", ex.GetType().Name);
            ct.ThrowIfCancellationRequested();
            result = await lookup() ?? throw new BillingException(503,
                "Billing confirmation is pending. Check my-subscriptions before trying again.");
        }
        claim.ProviderId = id(result);
        await db.SaveChangesAsync(ct);
        logger.LogInformation("Confirmed {Write}", claim.CustomerId == null ? "customer creation" : "enrollment");
        return (result, created);
    }

    public async Task ReconcileAsync(CancellationToken ct)
    {
        var cutoff = DateTimeOffset.UtcNow.AddMinutes(-1);
        var pending = await db.BillingClaims.Where(c => c.SiteKey == settings.SiteKey && c.ProviderId == null &&
            c.StartedAt < cutoff).OrderBy(c => c.StartedAt).Take(20).ToListAsync(ct);
        foreach (var claim in pending)
        {
            try
            {
                claim.ProviderId = claim.CustomerId == null
                    ? (await billing.FindCustomerAsync(claim.CustomerReference, ct))?.Id
                    : (await FindSubscriptionAsync(claim, ct))?.Id;
                // Never resend from the worker. Allow a new request only after a successful negative read
                // well beyond the entire request deadline. Failed reads leave the claim intact.
                if (claim.ProviderId == null && claim.StartedAt < DateTimeOffset.UtcNow.AddHours(-1))
                    db.BillingClaims.Remove(claim);
                await db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (ex is SdkException or BillingException or DbUpdateConcurrencyException)
            {
                db.Entry(claim).State = EntityState.Detached;
                logger.LogWarning("Billing reconciliation deferred ({Reason})", ex.GetType().Name);
            }
        }
    }
}

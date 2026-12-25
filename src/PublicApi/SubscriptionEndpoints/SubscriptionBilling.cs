using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Data.Billing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed record EnrollmentResult(ShopperSubscription? Subscription, bool Created);

internal sealed class SubscriptionBilling(CatalogContext db, MaxioGateway maxio, MaxioSettings settings,
    ILogger<SubscriptionBilling> log)
{
    private DbSet<BillingWriteClaim> Claims => db.Set<BillingWriteClaim>();
    private string Family => settings.ProductFamilyHandle!;

    public async Task<SubscriptionPlans> ListPlansAsync(CancellationToken ct) =>
        await maxio.ListPlansAsync(await maxio.ReadSiteAsync(ct), ct);

    public async Task<EnrollmentResult> EnrollAsync(ApplicationUser user, string plan, CancellationToken ct)
    {
        var site = await maxio.ReadSiteAsync(ct);
        var customerRef = Reference("eshc", site.Key, user.Id);
        var subscriptionRef = Reference("eshs", customerRef, Family, plan);
        var prior = await ReadClaimAsync(subscriptionRef, ct);
        if (prior is not null)
        {
            var found = await ReadEnrollmentAsync(prior, ct);
            if (found is not null) await RecordResultAsync(prior, found.Id, ct);
            else if (prior.ProviderId is not null) throw BillingProblem.InvalidProviderResponse();
            return new(found, false);
        }

        var offers = await maxio.ListPlansAsync(site, ct);
        if (!offers.IsComplete) throw new BillingProblem(503, "The plan catalog is incomplete. Try again later.");
        if (!offers.Plans.Any(x => x.Handle == plan)) throw new BillingProblem(422, "The selected plan is not available.");

        var customer = await EnsureCustomerAsync(site, customerRef, user, ct);
        if (customer is null)
            throw new BillingProblem(503, "The billing customer is being verified. No enrollment was submitted; try again shortly.");

        var existing = await maxio.FindSubscriptionAsync(subscriptionRef, customer.Value, customerRef, Family, plan, ct);
        if (existing is not null) return new(existing, false);

        var claim = new BillingWriteClaim
        {
            Reference = subscriptionRef, Site = site.Key, CustomerReference = customerRef,
            FamilyHandle = Family, PlanHandle = plan, CustomerId = customer, CreatedAt = DateTimeOffset.UtcNow
        };
        if (!await TryInsertClaimAsync(claim, ct)) return new(null, false);
        var created = false;
        var result = await SettleWriteAsync(claim, async () =>
        {
            var item = await maxio.CreateSubscriptionAsync(subscriptionRef, customer.Value, customerRef, Family, plan,
                site.PaymentCollectionMethod, ct);
            created = true;
            return item;
        }, token => ReadEnrollmentAsync(claim, token), item => item.Id, ct);
        return new(result, created);
    }

    private async Task<int?> EnsureCustomerAsync(BillingSite site, string reference, ApplicationUser user, CancellationToken ct)
    {
        var claimed = await ReadClaimAsync(reference, ct);
        var found = await maxio.FindCustomerAsync(reference, ct);
        if (found is { } id)
        {
            if (claimed is not null) await RecordResultAsync(claimed, id, ct);
            return id;
        }
        if (claimed is not null)
        {
            if (claimed.ProviderId is not null) throw BillingProblem.InvalidProviderResponse();
            return null;
        }

        if (user.Email is not { } email || !MailAddress.TryCreate(email, out var mailbox) || mailbox.Address != email)
            throw new BillingProblem(422, "An account email is required before subscribing.");
        var display = new string(mailbox.User.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_').Take(60).ToArray());
        if (display.Length == 0) display = "Shopper";

        var claim = new BillingWriteClaim
        {
            Reference = reference, Site = site.Key, CustomerReference = reference, CreatedAt = DateTimeOffset.UtcNow
        };
        if (!await TryInsertClaimAsync(claim, ct)) return null;
        var customer = await SettleWriteAsync(claim, async () => new CustomerMatch(
                await maxio.CreateCustomerAsync(reference, email, display, ct)),
            token => ReadCustomerAsync(reference, token), item => item.Id, ct);
        return customer?.Id;
    }

    public async Task<MySubscriptions> ListMineAsync(string userId, CancellationToken ct)
    {
        var site = await maxio.ReadSiteAsync(ct);
        var customerRef = Reference("eshc", site.Key, userId);
        var local = await Claims.AsNoTracking().Where(x => x.CustomerReference == customerRef &&
            (x.FamilyHandle == null || x.FamilyHandle == Family)).ToListAsync(ct);
        var customer = await maxio.FindCustomerAsync(customerRef, ct);
        if (customer is null && local.Any(x => x.ProviderId != null || x.CustomerId != null))
            throw BillingProblem.InvalidProviderResponse();
        var subscriptions = new List<ShopperSubscription>();
        var refs = new HashSet<string>(StringComparer.Ordinal);
        if (customer is { } customerId)
        {
            var knownCustomer = local.SingleOrDefault(x => x.PlanHandle == null);
            if (knownCustomer is not null) await RecordResultAsync(knownCustomer, customerId, ct);
            var result = await maxio.ListSubscriptionsAsync(customerId, ct);
            if (result is null || result.Any(x => x?.Subscription is null)) throw BillingProblem.InvalidProviderResponse();
            foreach (var envelope in result)
            {
                var subscription = envelope.Subscription!;
                if (subscription.Reference is not { } reference) continue;
                var localClaim = local.FirstOrDefault(x => x.Reference == reference && x.PlanHandle != null);
                var plan = localClaim?.PlanHandle ?? subscription.Product?.Handle;
                if (plan is null || reference != Reference("eshs", customerRef, Family, plan)) continue;
                var item = MaxioGateway.MapSubscription(subscription, reference, customerId, customerRef, Family, plan);
                if (!refs.Add(reference)) throw BillingProblem.InvalidProviderResponse();
                subscriptions.Add(item);
                if (localClaim is not null) await RecordResultAsync(localClaim, item.Id, ct);
            }
            if (local.Any(x => x.PlanHandle != null && x.ProviderId != null && !refs.Contains(x.Reference)))
                throw BillingProblem.InvalidProviderResponse();
        }
        var pending = local.Where(x => x.PlanHandle != null && x.ProviderId == null && !refs.Contains(x.Reference))
            .Select(x => x.PlanHandle!).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        return new(subscriptions.OrderBy(x => x.Id).ToArray(), pending);
    }

    private async Task<T?> SettleWriteAsync<T>(BillingWriteClaim claim, Func<Task<T>> write,
        Func<CancellationToken, Task<T?>> read, Func<T, int> providerId, CancellationToken ct) where T : class
    {
        T result;
        try { result = await write(); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The SDK may already have sent it. Keep the durable claim for the worker.
            return null;
        }
        catch (BillingProblem failure)
        {
            // A reset, timeout or malformed result may hide a committed write. Never send it again.
            T? found = null;
            var lookupCompleted = false;
            try
            {
                found = await read(ct);
                lookupCompleted = true;
            }
            catch (BillingProblem) { /* Do not treat an unusable lookup as proof of absence. */ }
            if (found is not null)
            {
                await RecordResultAsync(claim, providerId(found), ct);
                return found;
            }
            if (lookupCompleted && failure.IsDefiniteRefusal)
            {
                await ReleaseAsync(claim, ct);
                throw;
            }
            log.LogWarning("Maxio {WriteKind} outcome is pending reconciliation", claim.PlanHandle is null ? "customer" : "enrollment");
            return null;
        }
        // The durable claim also covers cancellation, crash, or a local save failure after dispatch.
        await RecordResultAsync(claim, providerId(result), ct);
        return result;
    }

    private Task<BillingWriteClaim?> ReadClaimAsync(string reference, CancellationToken ct) =>
        Claims.AsNoTracking().SingleOrDefaultAsync(x => x.Reference == reference, ct);

    private async Task<bool> TryInsertClaimAsync(BillingWriteClaim claim, CancellationToken ct)
    {
        Claims.Add(claim);
        try { await db.SaveChangesAsync(ct); }
        catch (Exception ex) when ((db.Database.IsInMemory() && ex is ArgumentException) ||
            ex is DbUpdateException { InnerException: SqlException { Number: 2601 or 2627 } })
        {
            db.Entry(claim).State = EntityState.Detached;
            if (await ReadClaimAsync(claim.Reference, ct) is not null) return false;
            throw;
        }
        db.Entry(claim).State = EntityState.Detached;
        return true;
    }

    private async Task RecordResultAsync(BillingWriteClaim claim, int id, CancellationToken ct)
    {
        if (claim.ProviderId == id) return;
        if (claim.ProviderId is not null) throw BillingProblem.InvalidProviderResponse();
        db.Attach(claim);
        claim.ProviderId = id;
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException)
        {
            if ((await ReadClaimAsync(claim.Reference, ct))?.ProviderId != id) throw;
        }
        finally { db.Entry(claim).State = EntityState.Detached; }
    }

    private async Task ReleaseAsync(BillingWriteClaim claim, CancellationToken ct)
    {
        Claims.Remove(claim);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { /* A concurrent reconciler confirmed the same reference. */ }
        finally { db.Entry(claim).State = EntityState.Detached; }
    }

    private Task<ShopperSubscription?> ReadEnrollmentAsync(BillingWriteClaim claim, CancellationToken ct) =>
        maxio.FindSubscriptionAsync(claim.Reference, claim.CustomerId!.Value, claim.CustomerReference,
            claim.FamilyHandle!, claim.PlanHandle!, ct);

    private sealed record CustomerMatch(int Id);
    private async Task<CustomerMatch?> ReadCustomerAsync(string reference, CancellationToken ct) =>
        await maxio.FindCustomerAsync(reference, ct) is { } id ? new(id) : null;

    public async Task ReconcileAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var due = now.AddMinutes(-1);
        if (!await Claims.AnyAsync(x => x.ProviderId == null && x.CreatedAt < due, ct)) return;
        var site = await maxio.ReadSiteAsync(ct);
        var batch = await Claims.AsNoTracking().Where(x => x.Site == site.Key && x.ProviderId == null &&
            x.CreatedAt < due && (x.LastCheckedAt == null || x.LastCheckedAt < due))
            .OrderBy(x => x.LastCheckedAt).ThenBy(x => x.CreatedAt).Take(10).ToListAsync(ct);
        foreach (var claim in batch)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var id = claim.PlanHandle is null
                    ? await maxio.FindCustomerAsync(claim.Reference, ct)
                    : (await ReadEnrollmentAsync(claim, ct))?.Id;
                if (id is { } resolved)
                {
                    await RecordResultAsync(claim, resolved, ct);
                    continue;
                }
            }
            catch (BillingProblem) { /* The gateway logged the failure; the claim stays pending. */ }
            if (claim.CreatedAt < now.AddHours(-1)) log.LogWarning("A Maxio write still needs reconciliation after one hour");
            db.Attach(claim);
            claim.LastCheckedAt = now;
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateConcurrencyException) { /* Already settled or released by the foreground request. */ }
            finally { db.Entry(claim).State = EntityState.Detached; }
        }
    }

    internal static string Reference(string prefix, params string[] parts) =>
        $"{prefix}-{Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(parts))).ToLowerInvariant()}";
}

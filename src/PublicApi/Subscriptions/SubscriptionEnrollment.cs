using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed record EnrollmentResult(ShopperSubscription? Subscription, bool Created);

internal sealed class SubscriptionEnrollment(CatalogContext db, MaxioBilling billing, ILogger<SubscriptionEnrollment> logger)
{
    public async Task<SubscriptionPlansResponse> ListPlansAsync(CancellationToken ct)
    {
        var site = await billing.GetSiteAsync(ct);
        var (products, isPartial) = await billing.ListEligiblePlansAsync(ct);
        return new(products.Select(p => new SubscriptionPlan(p.Handle!, p.Name!, p.Description,
            p.PriceInCents!.Value, site.Currency!, p.Interval!.Value, p.IntervalUnit!.Value)).ToArray(), isPartial);
    }

    public async Task<EnrollmentResult> SubscribeAsync(ApplicationUser shopper, string handle, CancellationToken ct)
    {
        var site = await billing.GetSiteAsync(ct);
        var siteId = site.Id!.Value;
        var enrollment = NewClaim(siteId, shopper.Id, handle);
        var existing = await db.BillingClaims.AsNoTracking().SingleOrDefaultAsync(x => x.Id == enrollment.Id, ct);
        if (existing is not null)
            return await ReplayAsync(existing, ct);

        var (products, isPartial) = await billing.ListEligiblePlansAsync(ct);
        if (isPartial)
            throw new BillingException(503, "The plan catalog is temporarily incomplete.");
        var plan = products.SingleOrDefault(p => p.Handle == handle)
            ?? throw new BillingException(400, "That subscription plan is not offered.");
        if (string.IsNullOrWhiteSpace(shopper.Email))
            throw new BillingException(409, "Your account needs an email address before you can subscribe.");

        var customer = NewClaim(siteId, shopper.Id);
        var customerResult = await EnsureAsync(customer,
            t => billing.FindCustomerAsync(customer.Id, t),
            t => billing.CreateCustomerAsync(customer.Id, shopper.Email, t), c => c.Id!.Value, ct);
        if (customerResult.Value is null)
            throw new BillingException(409, "Billing account confirmation is pending. Try subscribing again shortly.");

        enrollment = NewClaim(siteId, shopper.Id, handle, customerResult.Value.Id);
        var key = ReferenceOf(enrollment);
        var result = await EnsureAsync(enrollment,
            t => billing.FindSubscriptionAsync(key, t),
            t => billing.CreateSubscriptionAsync(key, plan.DefaultProductPricePointId, site.RelationshipInvoicingEnabled == true, t), s => s.Id!.Value, ct);
        return new(result.Value is null ? null : MaxioBilling.ToShopperSubscription(result.Value), result.Created);
    }

    public async Task<MySubscriptionsResponse> ListMineAsync(string shopperId, CancellationToken ct)
    {
        var siteId = (await billing.GetSiteAsync(ct)).Id!.Value;
        var customer = await billing.FindCustomerAsync(NewClaim(siteId, shopperId).Id, ct);
        var subscriptions = new List<ShopperSubscription>();
        if (customer is not null)
        {
            var results = await billing.ListSubscriptionsAsync(customer.Id!.Value, ct);
            foreach (var item in results)
            {
                var s = item?.Subscription;
                if (s?.Id is > 0 && s.Customer?.Id == customer.Id && s.Product?.Handle is { Length: > 0 } handle &&
                    s.Reference == NewClaim(siteId, shopperId, handle).Id)
                    subscriptions.Add(MaxioBilling.ToShopperSubscription(s));
            }
        }
        var pending = await db.BillingClaims.AsNoTracking()
            .Where(x => x.SiteId == siteId && x.ShopperId == shopperId && x.ProductHandle != null && x.ProviderId == null)
            .Select(x => x.ProductHandle!).ToArrayAsync(ct);
        return new(subscriptions.OrderBy(s => s.ProductHandle, StringComparer.Ordinal).ToArray(),
            pending.Except(subscriptions.Select(x => x.ProductHandle), StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray());
    }

    // A committed claim is also the marker for an uncertain write. Workers only read Maxio;
    // even a stale claim with a missing lookup never authorizes a second POST.
    public async Task ReconcileBatchAsync(CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var due = db.BillingClaims.Where(x => x.ProviderId == null && x.NextCheckUtc <= now);
        if (!await due.AnyAsync(ct))
            return;
        var siteId = (await billing.GetSiteAsync(ct)).Id!.Value;
        var claims = await due.Where(x => x.SiteId == siteId)
            .OrderBy(x => x.NextCheckUtc).Take(10).ToListAsync(ct);
        foreach (var claim in claims)
        {
            int? id = null;
            try
            {
                id = claim.ProductHandle is null
                    ? (await billing.FindCustomerAsync(claim.Id, ct))?.Id
                    : (await billing.FindSubscriptionAsync(ReferenceOf(claim), ct))?.Id;
            }
            catch (BillingException)
            {
                // A read failure is not proof of absence. Keep the claim and recheck later.
            }
            if (id is int providerId)
                await CompleteAsync(claim, providerId, ct);
            else
            {
                claim.NextCheckUtc = DateTime.UtcNow.AddMinutes(2);
                await UpdateAsync(claim, ct);
            }
        }
    }

    private async Task<EnrollmentResult> ReplayAsync(BillingClaim claim, CancellationToken ct)
    {
        var existing = await billing.FindSubscriptionAsync(ReferenceOf(claim), ct);
        if (existing is null && claim.ProviderId is not null)
            throw new BillingException(502, "The confirmed subscription could not be retrieved from billing.");
        if (existing is not null && claim.ProviderId is null)
        {
            db.BillingClaims.Attach(claim);
            await CompleteAsync(claim, existing.Id!.Value, ct);
        }
        return new(existing is null ? null : MaxioBilling.ToShopperSubscription(existing), false);
    }

    private async Task<(T? Value, bool Created)> EnsureAsync<T>(BillingClaim claim,
        Func<CancellationToken, Task<T?>> find, Func<CancellationToken, Task<T>> create,
        Func<T, int> getId, CancellationToken ct) where T : class
    {
        var ownsClaim = await TryClaimAsync(claim, ct);
        T? existing;
        try
        {
            existing = await find(ct);
        }
        catch when (ownsClaim)
        {
            // No upstream write has started. It is safe to release our claim.
            await ReleaseAsync(claim);
            throw;
        }
        if (existing is not null)
        {
            if (ownsClaim)
                await CompleteAsync(claim, getId(existing), ct);
            return (existing, false);
        }
        if (!ownsClaim)
            return (null, false);
        if (ct.IsCancellationRequested)
        {
            await ReleaseAsync(claim);
            ct.ThrowIfCancellationRequested();
        }

        T created;
        try
        {
            created = await create(ct);
        }
        catch (Exception ex) when (ex is SdkException or BillingException or OperationCanceledException)
        {
            if (ex is AuthSchemeException || ex is ApiException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden })
            {
                await ReleaseAsync(claim);
                throw new BillingException(502, "Billing could not authorize the enrollment.");
            }
            logger.LogWarning("Maxio write {Claim} is unconfirmed ({FailureType}, {Status})", claim.Id,
                ex.GetType().Name, ex is ApiException api ? (int?)api.StatusCode : null);
            if (!ct.IsCancellationRequested)
            {
                try
                {
                    existing = await find(ct);
                    if (existing is not null)
                    {
                        await CompleteAsync(claim, getId(existing), ct);
                        return (existing, true);
                    }
                }
                catch (BillingException)
                {
                    // The persisted claim remains eligible for the hosted reconciliation loop.
                }
            }
            return (null, false);
        }
        await CompleteAsync(claim, getId(created), ct);
        return (created, true);
    }

    private async Task<bool> TryClaimAsync(BillingClaim claim, CancellationToken ct)
    {
        if (await db.BillingClaims.AsNoTracking().AnyAsync(x => x.Id == claim.Id, ct))
            return false;
        db.BillingClaims.Add(claim);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (
            ex is DbUpdateException { InnerException: SqlException { Number: 2601 or 2627 } } ||
            ex is ArgumentException && db.Database.IsInMemory())
        {
            db.Entry(claim).State = EntityState.Detached;
            if (await db.BillingClaims.AsNoTracking().AnyAsync(x => x.Id == claim.Id, ct))
                return false;
            throw;
        }
    }

    private async Task CompleteAsync(BillingClaim claim, int id, CancellationToken ct)
    {
        claim.ProviderId = id;
        await UpdateAsync(claim, ct);
        logger.LogInformation("Confirmed billing claim {Claim}", claim.Id);
    }

    private async Task UpdateAsync(BillingClaim claim, CancellationToken ct)
    {
        claim.Version = Guid.NewGuid();
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { db.Entry(claim).State = EntityState.Detached; }
    }

    private async Task ReleaseAsync(BillingClaim claim)
    {
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        db.BillingClaims.Remove(claim);
        try { await db.SaveChangesAsync(cleanup.Token); }
        catch (DbUpdateConcurrencyException) { db.Entry(claim).State = EntityState.Detached; }
    }

    private static BillingClaim NewClaim(int siteId, string shopperId, string? plan = null, int? customerId = null)
    {
        var hash = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { siteId, shopperId, plan }));
        return new BillingClaim
        {
            Id = $"eshop-{(plan is null ? 'c' : 's')}-{Convert.ToHexString(hash).ToLowerInvariant()}",
            SiteId = siteId,
            ShopperId = shopperId,
            ProductHandle = plan,
            CustomerId = customerId,
            NextCheckUtc = DateTime.UtcNow.AddMinutes(1)
        };
    }

    private static BillingReference ReferenceOf(BillingClaim claim) => new(claim.Id, claim.CustomerId, claim.ProductHandle);
}

using System;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Linq;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class SubscriptionBilling(MaxioBillingGateway gateway, BillingClaimStore claims,
    ILogger<SubscriptionBilling> logger)
{
    public async Task<SubscriptionPlans> GetPlansAsync(CancellationToken ct) =>
        await gateway.ListPlansAsync(await gateway.ReadSiteAsync(ct), ct);

    public async Task<MySubscriptions> GetOwnSubscriptionsAsync(string userId, CancellationToken ct)
    {
        await gateway.ReadSiteAsync(ct);
        var customer = await gateway.LookupCustomerAsync(CustomerReference(userId), ct);
        return customer is { } id ? await gateway.ListSubscriptionsAsync(id, ct) : new MySubscriptions([]);
    }

    public async Task<EnrollmentResult> SubscribeAsync(ApplicationUser user, SubscribeRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.ProductHandle) || request.ProductHandle.Length > 200 ||
            request.FirstName?.Length > 100 || request.LastName?.Length > 100)
            throw new BillingFailure(400, "invalidEnrollment", "Supply a valid productHandle and optional first and last names.");

        var site = await gateway.ReadSiteAsync(ct);
        var plan = await RequireOfferedPlanAsync(site, request.ProductHandle, ct);
        var customerId = await EnsureOwnCustomerAsync(site.Id, user, request, ct);
        if (customerId is not { } id) return new EnrollmentResult(null, false);

        var reference = Reference("subscription", $"{id}:{plan.ProductHandle}");
        var existing = await gateway.LookupEnrollmentAsync(id, plan.ProductHandle, reference, ct);
        if (existing is not null) return new EnrollmentResult(existing, false);

        var claim = NewClaim(site.Id, reference, id, plan.ProductHandle);
        if (!await claims.TryInsertAsync(claim, ct)) return new EnrollmentResult(null, false);
        SubscriptionDetails created;
        try
        {
            created = await gateway.CreateSubscriptionAsync(site, id, plan.ProductHandle, reference, ct);
        }
        catch (Exception ex) when (ex is BillingFailure or OperationCanceledException)
        {
            using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var found = await RecoverAsync(() => gateway.LookupEnrollmentAsync(id, plan.ProductHandle, reference, recovery.Token));
            if (found is not null)
            {
                await RecordAsync(claim, found.SubscriptionId);
                return new EnrollmentResult(found, false);
            }
            if (ex is BillingFailure { Uncertain: false })
            {
                await RecordAsync(claim, null, release: true);
                throw;
            }
            return new EnrollmentResult(null, false);
        }
        await RecordAsync(claim, created.SubscriptionId);
        return new EnrollmentResult(created, true);
    }

    private async Task<SubscriptionPlan> RequireOfferedPlanAsync(BillingSite site, string handle, CancellationToken ct)
    {
        var offers = await gateway.ListPlansAsync(site, ct);
        if (!offers.IsComplete)
            throw new BillingFailure(503, "offerCatalogIncomplete", "The offer catalog is temporarily incomplete.");
        return offers.Items.SingleOrDefault(p => p.ProductHandle == handle)
            ?? throw new BillingFailure(404, "planNotOffered", "The requested subscription plan is not offered.");
    }

    private async Task<int?> EnsureOwnCustomerAsync(int siteId, ApplicationUser user, SubscribeRequest request, CancellationToken ct)
    {
        var reference = CustomerReference(user.Id);
        var existing = await gateway.LookupCustomerAsync(reference, ct);
        if (existing is not null) return existing;
        if (string.IsNullOrWhiteSpace(user.Email))
            throw new BillingFailure(422, "emailRequired", "Your account needs an email address before enrolling.");

        var claim = NewClaim(siteId, reference);
        if (!await claims.TryInsertAsync(claim, ct)) return null;
        int created;
        try
        {
            created = await gateway.CreateCustomerAsync(reference,
                NameOrDefault(request.FirstName, "eShop"), NameOrDefault(request.LastName, "Shopper"), user.Email, ct);
        }
        catch (Exception ex) when (ex is BillingFailure or OperationCanceledException)
        {
            using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var found = await RecoverAsync(() => gateway.LookupCustomerAsync(reference, recovery.Token));
            if (found is not null)
            {
                await RecordAsync(claim, found);
                return found;
            }
            if (ex is BillingFailure { Uncertain: false })
            {
                await RecordAsync(claim, null, release: true);
                throw;
            }
            return null;
        }
        await RecordAsync(claim, created);
        return created;
    }

    private async Task<T?> RecoverAsync<T>(Func<Task<T?>> lookup)
    {
        try { return await lookup(); }
        catch (Exception ex) when (ex is BillingFailure or OperationCanceledException)
        {
            logger.LogWarning("Immediate billing reconciliation could not confirm a result; the claim remains reserved");
            return default;
        }
    }

    private async Task RecordAsync(BillingWriteClaim claim, int? id, bool release = false)
    {
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try { await claims.UpdateAsync(claim, id, release, cleanup.Token); }
        catch (Exception ex) when (ex is Microsoft.EntityFrameworkCore.DbUpdateException or
                                   Microsoft.Data.SqlClient.SqlException or OperationCanceledException)
        {
            logger.LogError("Billing claim finalization failed; the saved reservation remains available for reconciliation");
        }
    }

    private static string NameOrDefault(string? name, string fallback) => string.IsNullOrWhiteSpace(name) ? fallback : name.Trim();
    private static string CustomerReference(string userId) => Reference("customer", userId);
    private static string Reference(string kind, string value) =>
        $"eshop-{kind}-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant()}";

    private static BillingWriteClaim NewClaim(int siteId, string reference, int? customerId = null, string? handle = null)
    {
        var now = DateTimeOffset.UtcNow;
        return new BillingWriteClaim { SiteId = siteId, Reference = reference, CustomerId = customerId,
            ProductHandle = handle, CreatedAt = now, CheckAfter = now.AddSeconds(30) };
    }
}

internal sealed record EnrollmentResult(SubscriptionDetails? Subscription, bool Created);

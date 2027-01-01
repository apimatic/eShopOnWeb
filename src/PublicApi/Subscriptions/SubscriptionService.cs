using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public record SubscriptionPlan(string Handle, string Name, long PriceInCents, string Currency, int Interval, string IntervalUnit,
    long? InitialChargeInCents, long? TrialPriceInCents, int? TrialInterval, string? TrialIntervalUnit,
    string PaymentCollectionMethod);
public record SubscriptionView(long Id, string? PlanHandle, string? PlanName, long PriceInCents, string Currency,
    string? State, DateTimeOffset? NextBillingDate, string? PaymentCollectionMethod, long BalanceInCents);
public record EnrollmentResult(SubscriptionView? Subscription, bool Pending);

public sealed class SubscriptionService
{
    private readonly MaxioClient _maxio;
    private readonly AppIdentityDbContext _db;
    // EF's in-memory provider does not enforce relational unique constraints.
    private static readonly SemaphoreSlim EnrollmentGate = new(1, 1);

    public SubscriptionService(MaxioClient maxio, AppIdentityDbContext db) { _maxio = maxio; _db = db; }
    private static string Escape(string value) => Uri.EscapeDataString(value);
    private static string? String(JsonElement value, string property) =>
        value.TryGetProperty(property, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
    private static string CustomerReference(ApplicationUser user) => "eshop-user-" + user.Id;

    private async Task<JsonElement> Site(CancellationToken ct)
    {
        return (await _maxio.GetAsync("site.json", false, ct))!.Value.GetProperty("site");
    }

    private async Task<string> Currency(CancellationToken ct) =>
        String(await Site(ct), "currency") ?? throw new InvalidOperationException("Billing currency unavailable.");

    private static string InvoiceMethod(JsonElement site) =>
        site.GetProperty("relationship_invoicing_enabled").GetBoolean() ? "remittance" : "invoice";

    private static long? Long(JsonElement value, string property) =>
        value.TryGetProperty(property, out var p) && p.ValueKind == JsonValueKind.Number ? p.GetInt64() : null;

    private bool InFamily(JsonElement product) =>
        product.TryGetProperty("product_family", out var family) &&
        family.ValueKind == JsonValueKind.Object && String(family, "handle") == _maxio.Family;

    private static bool CanEnroll(JsonElement product) =>
        product.TryGetProperty("require_credit_card", out var required) && required.ValueKind == JsonValueKind.False &&
        product.TryGetProperty("product_family", out var family) && family.ValueKind == JsonValueKind.Object &&
        (!family.TryGetProperty("archived_at", out var familyArchived) || familyArchived.ValueKind == JsonValueKind.Null) &&
        (!product.TryGetProperty("archived_at", out var archived) || archived.ValueKind == JsonValueKind.Null);

    public async Task<IReadOnlyList<SubscriptionPlan>> Plans(CancellationToken ct)
    {
        var products = await _maxio.ListAsync("products.json", "product", ct);
        var site = await Site(ct);
        var currency = String(site, "currency") ?? throw new InvalidOperationException("Billing currency unavailable.");
        var invoiceMethod = InvoiceMethod(site);
        return products.Where(p => InFamily(p) && String(p, "handle") != null && CanEnroll(p))
            .Select(p => new SubscriptionPlan(String(p, "handle")!, String(p, "name")!,
                p.GetProperty("price_in_cents").GetInt64(), currency, p.GetProperty("interval").GetInt32(),
                String(p, "interval_unit")!, Long(p, "initial_charge_in_cents"), Long(p, "trial_price_in_cents"),
                (int?)Long(p, "trial_interval"), String(p, "trial_interval_unit"), invoiceMethod)).ToList();
    }

    private async Task<JsonElement?> Customer(ApplicationUser user, CancellationToken ct)
    {
        var result = await _maxio.GetAsync("customers/lookup.json?reference=" + Escape(CustomerReference(user)), true, ct);
        return result?.GetProperty("customer");
    }

    private async Task<JsonElement> EnsureCustomer(ApplicationUser user, CancellationToken ct)
    {
        var existing = await Customer(user, ct);
        if (existing.HasValue) return existing.Value;
        try
        {
            var result = await _maxio.PostAsync("customers.json", new
            {
                customer = new { first_name = user.UserName ?? "Shopper", last_name = "Customer",
                    email = user.Email, reference = CustomerReference(user) },
                uniqueness_token = Guid.NewGuid().ToString()
            }, ct);
            return result.GetProperty("customer");
        }
        catch (MaxioException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity || ex.StatusCode == HttpStatusCode.Conflict)
        {
            var customer = await Customer(user, ct);
            if (customer.HasValue) return customer.Value;
            throw;
        }
    }

    private async Task<JsonElement?> LookupSubscription(string reference, CancellationToken ct)
    {
        var response = await _maxio.GetAsync("subscriptions/lookup.json?reference=" + Escape(reference), true, ct);
        return response?.GetProperty("subscription");
    }

    private static SubscriptionView ToView(JsonElement subscription, string currency)
    {
        var product = subscription.TryGetProperty("product", out var p) && p.ValueKind == JsonValueKind.Object ? p : default;
        var next = String(subscription, "current_period_ends_at");
        return new SubscriptionView(subscription.GetProperty("id").GetInt64(),
            product.ValueKind == JsonValueKind.Object ? String(product, "handle") : null,
            product.ValueKind == JsonValueKind.Object ? String(product, "name") : null,
            subscription.GetProperty("product_price_in_cents").GetInt64(), currency,
            String(subscription, "state"), DateTimeOffset.TryParse(next, out var date) ? date : null,
            String(subscription, "payment_collection_method"),
            subscription.GetProperty("balance_in_cents").GetInt64());
    }

    public async Task<IReadOnlyList<SubscriptionView>> Mine(ApplicationUser user, CancellationToken ct)
    {
        var customer = await Customer(user, ct);
        if (!customer.HasValue) return Array.Empty<SubscriptionView>();
        var subscriptions = await _maxio.ListAsync($"customers/{customer.Value.GetProperty("id").GetInt64()}/subscriptions.json", "subscription", ct);
        var currency = await Currency(ct);
        return subscriptions.Where(s => s.TryGetProperty("product", out var p) && p.ValueKind == JsonValueKind.Object && InFamily(p))
            .Select(s => ToView(s, currency)).ToList();
    }

    public async Task<EnrollmentResult?> Enroll(ApplicationUser user, string productHandle, CancellationToken ct)
    {
        await EnrollmentGate.WaitAsync(ct);
        try
        {
            var attempt = await _db.SubscriptionAttempts.FindAsync(new object[] { user.Id, productHandle }, ct);
            if (attempt != null)
                return await Reconcile(attempt.Reference, ct);

            var productResponse = await _maxio.GetAsync("products/handle/" + Escape(productHandle) + ".json", true, ct);
            if (!productResponse.HasValue) return null;
            var product = productResponse.Value.GetProperty("product");
            if (!InFamily(product) || String(product, "handle") != productHandle || !CanEnroll(product))
                return null;
            var customer = await EnsureCustomer(user, ct);
            var invoiceMethod = InvoiceMethod(await Site(ct));
            attempt = new SubscriptionAttempt { UserId = user.Id, ProductHandle = productHandle, Reference = Guid.NewGuid().ToString() };
            _db.SubscriptionAttempts.Add(attempt);
            try { await _db.SaveChangesAsync(ct); }
            catch (DbUpdateException)
            {
                // Another host reserved this user/plan. It alone may submit the request.
                _db.Entry(attempt).State = EntityState.Detached;
                var other = await _db.SubscriptionAttempts.FindAsync(new object[] { user.Id, productHandle }, ct);
                if (other == null) throw;
                return await Reconcile(other.Reference, ct);
            }

            try
            {
                var result = await _maxio.PostAsync("subscriptions.json", new
                {
                    subscription = new { product_handle = productHandle, customer_id = customer.GetProperty("id").GetInt64(),
                        reference = attempt.Reference, payment_collection_method = invoiceMethod },
                    uniqueness_token = attempt.Reference
                }, ct);
                var id = result.GetProperty("subscription").GetProperty("id").GetInt64();
                var read = (await _maxio.GetAsync($"subscriptions/{id}.json", false, ct))!.Value.GetProperty("subscription");
                return new EnrollmentResult(ToView(read, await Currency(ct)), false);
            }
            catch (MaxioException ex) when (ex.StatusCode == HttpStatusCode.Conflict ||
                (int)ex.StatusCode >= 500 || ex.StatusCode == HttpStatusCode.RequestTimeout)
            {
                return await Reconcile(attempt.Reference, ct);
            }
            catch (HttpRequestException) { return new EnrollmentResult(null, true); }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested) { return new EnrollmentResult(null, true); }
        }
        finally { EnrollmentGate.Release(); }
    }

    private async Task<EnrollmentResult> Reconcile(string reference, CancellationToken ct)
    {
        var subscription = await LookupSubscription(reference, ct);
        return subscription.HasValue
            ? new EnrollmentResult(ToView(subscription.Value, await Currency(ct)), false)
            : new EnrollmentResult(null, true);
    }
}

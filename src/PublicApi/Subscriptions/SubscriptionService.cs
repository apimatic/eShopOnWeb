using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public record PlanDto(string Handle, string Name, long PriceInCents, string Currency, int Interval, string IntervalUnit);
public record SubscriptionDto(long Id, string? PlanHandle, string? PlanName, long PriceInCents, string Currency, int? Interval, string? IntervalUnit, string? State, DateTimeOffset? NextBillingDate, string? PaymentCollectionMethod);
public sealed class SignupPendingException : Exception { }

public sealed class SubscriptionService
{
    private readonly MaxioClient _maxio;
    private readonly AppIdentityDbContext _db;
    private readonly UserManager<ApplicationUser> _users;
    public SubscriptionService(MaxioClient maxio, AppIdentityDbContext db, UserManager<ApplicationUser> users) => (_maxio, _db, _users) = (maxio, db, users);

    private static string Esc(string value) => Uri.EscapeDataString(value);
    private static string CustomerReference(string userId) => "eshop-user-" + userId;
    private async Task<JsonNode> Site(CancellationToken ct) => (await _maxio.GetAsync("site.json", ct))!["site"]!;
    private static string Currency(JsonNode site) => site["currency"]?.GetValue<string>() ?? throw new InvalidOperationException("Missing site currency.");

    public async Task<List<PlanDto>> Plans(CancellationToken ct)
    {
        var site = await Site(ct);
        return await Plans(site, ct);
    }

    private async Task<List<PlanDto>> Plans(JsonNode site, CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        for (var page = 1; ; page++)
        {
            var items = (JsonArray)(await _maxio.GetAsync($"products.json?page={page}&per_page=200", ct))!;
            foreach (var item in items)
            {
                var product = item!["product"]!;
                if (product["archived_at"] != null || product["product_family"]?["handle"]?.GetValue<string>() != _maxio.Family || product["handle"] == null) continue;
                plans.Add(new PlanDto(product["handle"]!.GetValue<string>(), product["name"]!.GetValue<string>(), product["price_in_cents"]!.GetValue<long>(), Currency(site), product["interval"]!.GetValue<int>(), product["interval_unit"]!.GetValue<string>()));
            }
            if (items.Count < 200) return plans;
        }
    }

    private async Task<JsonNode?> Customer(string userId, CancellationToken ct) => (await _maxio.GetAsync($"customers/lookup.json?reference={Esc(CustomerReference(userId))}", ct, true))?["customer"];

    private async Task<JsonNode> EnsureCustomer(ApplicationUser user, CancellationToken ct)
    {
        var customer = await Customer(user.Id, ct);
        if (customer != null) return customer;
        if (string.IsNullOrWhiteSpace(user.Email)) throw new InvalidOperationException("The account must have an email address.");
        try
        {
            var created = await _maxio.PostAsync("customers.json", new { customer = new { first_name = user.Email, last_name = "Customer", email = user.Email, reference = CustomerReference(user.Id) }, uniqueness_token = Guid.NewGuid().ToString() }, ct);
            return created!["customer"]!;
        }
        catch (MaxioException ex) when (ex.Status == HttpStatusCode.UnprocessableEntity || ex.Status == HttpStatusCode.Conflict)
        {
            // Another request may have created the uniquely referenced customer.
            var found = await Customer(user.Id, ct);
            if (found == null) throw;
            return found;
        }
    }

    private static SubscriptionDto ConvertSubscription(JsonNode sub, string currency)
    {
        var product = sub["product"];
        return new SubscriptionDto(sub["id"]!.GetValue<long>(), product?["handle"]?.GetValue<string>(), product?["name"]?.GetValue<string>(), sub["product_price_in_cents"]?.GetValue<long>() ?? 0, sub["currency"]?.GetValue<string>() ?? currency, product?["interval"]?.GetValue<int>(), product?["interval_unit"]?.GetValue<string>(), sub["state"]?.GetValue<string>(), sub["current_period_ends_at"]?.GetValue<DateTimeOffset>(), sub["payment_collection_method"]?.GetValue<string>());
    }

    public async Task<List<SubscriptionDto>> Mine(string userId, CancellationToken ct)
    {
        if (await _users.FindByIdAsync(userId) == null) throw new UnauthorizedAccessException();
        var customer = await Customer(userId, ct);
        if (customer == null) return new();
        var site = await Site(ct);
        var results = new List<SubscriptionDto>();
        for (var page = 1; ; page++)
        {
            var items = (JsonArray)(await _maxio.GetAsync($"customers/{customer["id"]!.GetValue<long>()}/subscriptions.json?page={page}&per_page=200", ct))!;
            results.AddRange(items.Select(x => ConvertSubscription(x!["subscription"]!, Currency(site))));
            if (items.Count < 200) return results;
        }
    }

    private async Task<JsonNode?> Lookup(Guid token, string userId, CancellationToken ct)
    {
        var response = await _maxio.GetAsync($"subscriptions/lookup.json?reference={Esc("eshop-" + token)}", ct, true);
        var sub = response?["subscription"];
        if (sub != null && sub["customer"]?["reference"]?.GetValue<string>() != CustomerReference(userId))
            throw new InvalidOperationException("Subscription ownership mismatch.");
        return sub;
    }

    public async Task<SubscriptionDto> Subscribe(string userId, string productHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(productHandle) || productHandle.Length > 128) throw new ArgumentException("Select a valid plan.");
        var user = await _users.FindByIdAsync(userId) ?? throw new UnauthorizedAccessException();
        var site = await Site(ct);
        var plan = (await Plans(site, ct)).FirstOrDefault(x => x.Handle == productHandle) ?? throw new ArgumentException("Plan is unavailable.");
        var customer = await EnsureCustomer(user, ct);
        var siteId = site["id"]!.GetValue<long>();
        var reservation = await _db.SubscriptionSignups.FindAsync(new object[] { siteId, userId, plan.Handle }, ct);
        if (reservation == null)
        {
            reservation = new SubscriptionSignup { SiteId = siteId, UserId = userId, ProductHandle = plan.Handle, Token = Guid.NewGuid(), CreatedAt = DateTimeOffset.UtcNow };
            _db.SubscriptionSignups.Add(reservation);
            try { await _db.SaveChangesAsync(ct); }
            catch (Exception ex) when (ex is DbUpdateException || ex is ArgumentException)
            {
                _db.Entry(reservation).State = EntityState.Detached;
                var found = await _db.SubscriptionSignups.FindAsync(new object[] { siteId, userId, plan.Handle }, ct);
                if (found == null) throw;
                reservation = found;
            }
        }
        var existing = await Lookup(reservation.Token, userId, ct);
        if (existing != null) return ConvertSubscription(existing, Currency(site));
        // Never issue a new request once Maxio's token may have expired.
        if (reservation.CreatedAt < DateTimeOffset.UtcNow.AddMinutes(-50)) throw new SignupPendingException();
        long id;
        try
        {
            var collectionMethod = site["relationship_invoicing_enabled"]?.GetValue<bool>() == true ? "remittance" : "invoice";
            var result = await _maxio.PostAsync("subscriptions.json", new { subscription = new { product_handle = plan.Handle, customer_id = customer["id"]!.GetValue<long>(), reference = "eshop-" + reservation.Token, payment_collection_method = collectionMethod }, uniqueness_token = reservation.Token.ToString() }, ct);
            id = result!["subscription"]!["id"]!.GetValue<long>();
        }
        catch (MaxioException ex) when (ex.Status == HttpStatusCode.Conflict)
        {
            existing = await Lookup(reservation.Token, userId, ct);
            if (existing != null) return ConvertSubscription(existing, Currency(site));
            throw new SignupPendingException();
        }
        catch (MaxioException ex) when (ex.Status == HttpStatusCode.UnprocessableEntity)
        {
            _db.SubscriptionSignups.Remove(reservation);
            await _db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
        catch (HttpRequestException) { throw new SignupPendingException(); }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested) { throw new SignupPendingException(); }
        var readBack = await _maxio.GetAsync($"subscriptions/{id}.json", ct);
        return ConvertSubscription(readBack!["subscription"]!, Currency(site));
    }
}

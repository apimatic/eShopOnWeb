using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

// Maxio owns customers, subscriptions and billing state. References identify an Identity
// user (and, for subscriptions, the chosen product) without exposing their email address.
public sealed class MaxioService
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly IHttpClientFactory _clients;
    private readonly MaxioOptions _config;

    public MaxioService(IHttpClientFactory clients, IOptions<MaxioOptions> config) { _clients = clients; _config = config.Value; }

    private HttpClient Client()
    {
        var key = _config.ApiKey;
        var subdomain = _config.Subdomain;
        var overrideUrl = _config.BaseUrl;
        if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(_config.ProductFamilyHandle))
            throw new MaxioFailure("Maxio configuration is incomplete.");
        if (string.IsNullOrWhiteSpace(overrideUrl) && (string.IsNullOrWhiteSpace(subdomain) ||
            subdomain.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '-'))))
            throw new MaxioFailure("Maxio configuration is incomplete.");
        var value = string.IsNullOrWhiteSpace(overrideUrl) ? $"https://{subdomain}.chargify.com/" : overrideUrl;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)) ||
            !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            throw new MaxioFailure("Maxio base address is invalid.");
        var client = _clients.CreateClient("Maxio");
        client.BaseAddress = new Uri(value.EndsWith('/') ? value : value + "/");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(key + ":X")));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return client;
    }

    private static string Ref(string category, string value)
        => "eshop-" + category + "-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant()[..40];

    private async Task<JsonDocument?> SendAsync(HttpClient client, HttpMethod method, string path, object? body, CancellationToken ct, bool notFoundIsNull = false, bool collisionIsNull = false)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body != null) request.Content = new StringContent(JsonSerializer.Serialize(body, Json), Encoding.UTF8, "application/json");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (notFoundIsNull && response.StatusCode == HttpStatusCode.NotFound) return null;
        if (collisionIsNull && response.StatusCode == HttpStatusCode.Conflict) return null;
        if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            // A duplicate reference is documented by Maxio as a validation error.
            // Do not expose other provider validation details, which may contain PII.
            var error = await response.Content.ReadAsStringAsync(ct);
            if (collisionIsNull && error.Contains("Reference: must be unique", StringComparison.OrdinalIgnoreCase)) return null;
            throw new MaxioValidationFailure();
        }
        if (!response.IsSuccessStatusCode) throw new MaxioFailure("The billing service could not complete the request.");
        try { return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct); }
        catch (JsonException) { throw new MaxioFailure("The billing service returned an invalid response."); }
    }

    private static JsonElement Field(JsonElement e, string name) => e.TryGetProperty(name, out var v) ? v : default;
    private static string? Text(JsonElement e, string name) { var v = Field(e, name); return v.ValueKind == JsonValueKind.String ? v.GetString() : null; }
    private static long Number(JsonElement e, string name) { var v = Field(e, name); return v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var x) ? x : throw new MaxioFailure("The billing service returned an incomplete response."); }
    private static string Required(JsonElement e, string name) => Text(e, name) ?? throw new MaxioFailure("The billing service returned an incomplete response.");

    private async Task<(string Currency, bool Relationship)> SiteAsync(HttpClient client, CancellationToken ct)
    {
        using var d = await SendAsync(client, HttpMethod.Get, "site.json", null, ct);
        var site = Field(d!.RootElement, "site");
        var rel = Field(site, "relationship_invoicing_enabled");
        if (rel.ValueKind != JsonValueKind.True && rel.ValueKind != JsonValueKind.False) throw new MaxioFailure("The billing service returned an incomplete site configuration.");
        return (Required(site, "currency"), rel.GetBoolean());
    }

    private async Task<List<SubscriptionPlan>> PlansAsync(HttpClient client, string currency, CancellationToken ct)
    {
        var result = new List<SubscriptionPlan>();
        var family = Uri.EscapeDataString("handle:" + _config.ProductFamilyHandle);
        for (int page = 1; page <= 1000; page++)
        {
            using var d = await SendAsync(client, HttpMethod.Get, $"product_families/{family}/products.json?per_page=200&page={page}&include_archived=false", null, ct);
            if (d!.RootElement.ValueKind != JsonValueKind.Array) throw new MaxioFailure("The billing service returned an invalid catalog.");
            var count = 0;
            foreach (var wrapper in d.RootElement.EnumerateArray())
            {
                count++;
                var p = Field(wrapper, "product");
                if (Field(p, "archived_at").ValueKind == JsonValueKind.String) continue;
                result.Add(new SubscriptionPlan(Required(p, "handle"), Required(p, "name"), Number(p, "price_in_cents"), checked((int)Number(p, "interval")), Required(p, "interval_unit"), currency));
            }
            if (count < 200) return result;
        }
        throw new MaxioFailure("The billing catalog is too large to retrieve.");
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken ct)
    {
        using var client = Client();
        var site = await SiteAsync(client, ct);
        return await PlansAsync(client, site.Currency, ct);
    }

    private async Task<JsonDocument?> CustomerAsync(HttpClient client, string reference, CancellationToken ct)
        => await SendAsync(client, HttpMethod.Get, "customers/lookup.json?reference=" + Uri.EscapeDataString(reference), null, ct, notFoundIsNull: true);

    private async Task<JsonDocument?> SubscriptionAsync(HttpClient client, string reference, CancellationToken ct)
        => await SendAsync(client, HttpMethod.Get, "subscriptions/lookup.json?reference=" + Uri.EscapeDataString(reference), null, ct, notFoundIsNull: true);

    private async Task<JsonDocument> WaitForAsync(Func<Task<JsonDocument?>> lookup, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var found = await lookup();
            if (found != null) return found;
            await Task.Delay(TimeSpan.FromMilliseconds(200 * (attempt + 1)), ct);
        }
        throw new MaxioFailure("Billing is processing or could not validate this request. Retry later.");
    }

    private async Task<long> EnsureCustomerAsync(HttpClient client, ApplicationUser user, SubscribeRequest input, CancellationToken ct)
    {
        var reference = Ref("customer", user.Id);
        using var existing = await CustomerAsync(client, reference, ct);
        if (existing != null)
        {
            var found = Field(existing.RootElement, "customer");
            if (Required(found, "reference") != reference) throw new MaxioFailure("The billing service returned an inconsistent customer.");
            return Number(found, "id");
        }
        var body = new { customer = new { first_name = input.FirstName.Trim(), last_name = input.LastName.Trim(), email = user.Email, reference }, uniqueness_token = reference };
        using var created = await SendAsync(client, HttpMethod.Post, "customers.json", body, ct, collisionIsNull: true);
        using var recovered = created == null ? await WaitForAsync(() => CustomerAsync(client, reference, ct), ct) : null;
        var customer = Field((created ?? recovered)!.RootElement, "customer");
        if (Required(customer, "reference") != reference) throw new MaxioFailure("The billing service returned an inconsistent customer.");
        return Number(customer, "id");
    }

    private static ShopperSubscription MapSubscription(JsonElement s, string siteCurrency)
    {
        var product = Field(s, "product");
        var state = Required(s, "state");
        var end = Text(s, "current_period_ends_at");
        DateTimeOffset? date = null;
        var scheduledCancellation = Field(s, "cancel_at_end_of_period").ValueKind == JsonValueKind.True ||
            Text(s, "delayed_cancel_at") != null || Text(s, "scheduled_cancellation_at") != null;
        if ((state == "active" || state == "trialing") && !scheduledCancellation && end != null)
        {
            if (!DateTimeOffset.TryParse(end, out var parsed)) throw new MaxioFailure("The billing service returned an invalid billing date.");
            date = parsed;
        }
        if (product.ValueKind == JsonValueKind.Null)
            return new ShopperSubscription(Number(s, "id"), null, null, null, Text(s, "currency") ?? siteCurrency, state, date, null, null, Required(s, "payment_collection_method"));
        if (product.ValueKind != JsonValueKind.Object) throw new MaxioFailure("The billing service returned an incomplete response.");
        return new ShopperSubscription(Number(s, "id"), Required(product, "handle"), Required(product, "name"), Number(s, "product_price_in_cents"), Text(s, "currency") ?? siteCurrency, state, date, checked((int)Number(product, "interval")), Required(product, "interval_unit"), Required(s, "payment_collection_method"));
    }

    public async Task<ShopperSubscription> SubscribeAsync(ApplicationUser user, SubscribeRequest input, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(user.Email)) throw new MaxioFailure("Your account needs an email address before subscribing.");
        using var client = Client();
        var site = await SiteAsync(client, ct);
        var handle = input.ProductHandle.Trim();
        var reference = Ref("subscription", user.Id + "\n" + handle);
        using var existing = await SubscriptionAsync(client, reference, ct);
        long customerId;
        if (existing != null)
        {
            var customerReference = Ref("customer", user.Id);
            using var customer = await CustomerAsync(client, customerReference, ct);
            if (customer == null || Required(Field(customer.RootElement, "customer"), "reference") != customerReference)
                throw new MaxioFailure("The billing service returned an inconsistent customer.");
            customerId = Number(Field(customer.RootElement, "customer"), "id");
        }
        else
        {
            var plans = await PlansAsync(client, site.Currency, ct);
            if (!plans.Any(p => p.Handle == handle)) throw new PlanNotFound();
            customerId = await EnsureCustomerAsync(client, user, input, ct);
        }
        JsonDocument? created = null;
        JsonDocument? recovered = null;
        try
        {
            if (existing == null)
            {
                var body = new { subscription = new { customer_id = customerId, product_handle = handle, reference, payment_collection_method = site.Relationship ? "remittance" : "invoice" }, uniqueness_token = reference };
                created = await SendAsync(client, HttpMethod.Post, "subscriptions.json", body, ct, collisionIsNull: true);
                if (created == null) recovered = await WaitForAsync(() => SubscriptionAsync(client, reference, ct), ct);
            }
            var s = Field((existing ?? created ?? recovered)!.RootElement, "subscription");
            if (Required(s, "reference") != reference || Number(Field(s, "customer"), "id") != customerId || Required(Field(s, "product"), "handle") != handle)
                throw new MaxioFailure("The billing service returned an inconsistent subscription.");
            var result = MapSubscription(s, site.Currency);
            // A concurrent lookup can observe Maxio's transient pending state before the
            // create request finishes. Briefly refresh, but report the actual state if it persists.
            for (var attempt = 0; result.State == "pending" && result.NextBillingDate == null && attempt < 5; attempt++)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200 * (attempt + 1)), ct);
                using var refreshed = await SubscriptionAsync(client, reference, ct);
                if (refreshed == null) continue;
                var updated = Field(refreshed.RootElement, "subscription");
                if (Required(updated, "reference") != reference || Number(Field(updated, "customer"), "id") != customerId || Required(Field(updated, "product"), "handle") != handle)
                    throw new MaxioFailure("The billing service returned an inconsistent subscription.");
                result = MapSubscription(updated, site.Currency);
            }
            if (result.State != "active" && result.State != "trialing" && result.State != "pending" && result.State != "assessing")
                throw new SubscriptionNotActive(result.State);
            return result;
        }
        finally { created?.Dispose(); recovered?.Dispose(); }
    }

    public async Task<IReadOnlyList<ShopperSubscription>> MySubscriptionsAsync(ApplicationUser user, CancellationToken ct)
    {
        using var client = Client();
        var site = await SiteAsync(client, ct);
        var reference = Ref("customer", user.Id);
        using var customer = await CustomerAsync(client, reference, ct);
        if (customer == null) return Array.Empty<ShopperSubscription>();
        var found = Field(customer.RootElement, "customer");
        if (Required(found, "reference") != reference) throw new MaxioFailure("The billing service returned an inconsistent customer.");
        var customerId = Number(found, "id");
        using var d = await SendAsync(client, HttpMethod.Get, $"customers/{customerId}/subscriptions.json", null, ct);
        if (d!.RootElement.ValueKind != JsonValueKind.Array) throw new MaxioFailure("The billing service returned an invalid subscription list.");
        var subscriptions = new List<ShopperSubscription>();
        foreach (var item in d.RootElement.EnumerateArray())
        {
            var subscription = Field(item, "subscription");
            if (Number(Field(subscription, "customer"), "id") != customerId)
                throw new MaxioFailure("The billing service returned an inconsistent subscription.");
            subscriptions.Add(MapSubscription(subscription, site.Currency));
        }
        return subscriptions;
    }
}

public sealed class MaxioFailure : Exception { public MaxioFailure(string message) : base(message) { } }
public sealed class MaxioValidationFailure : Exception { }
public sealed class SubscriptionNotActive : Exception
{
    public string State { get; }
    public SubscriptionNotActive(string state) => State = state;
}
public sealed class PlanNotFound : Exception { }

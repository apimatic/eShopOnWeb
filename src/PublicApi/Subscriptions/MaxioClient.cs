using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public class MaxioOptions
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }
}

public class MaxioException : Exception
{
    public HttpStatusCode? StatusCode { get; }
    public MaxioException(HttpStatusCode? statusCode = null) : base("The billing service could not complete the request.") => StatusCode = statusCode;
}

public record Plan(string Handle, string Name, long? PriceInCents, string? Currency, int? Interval, string? IntervalUnit, bool RequiresPaymentMethod);
public record SubscriptionView(long Id, string? PlanHandle, string? PlanName, long? PriceInCents, string? Currency, string? State, DateTimeOffset? NextBillingDate, string? PaymentCollectionMethod);

public class MaxioClient
{
    private readonly HttpClient _http;
    private readonly MaxioOptions _options;
    private readonly string _baseUrl;
    public string Scope => _baseUrl + "|" + _options.ProductFamilyHandle;

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options)
    {
        _http = http;
        _options = options.Value;
        if (string.IsNullOrWhiteSpace(_options.ApiKey) || string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
            throw new InvalidOperationException("Maxio:ApiKey and Maxio:ProductFamilyHandle must be configured.");
        if (string.IsNullOrWhiteSpace(_options.BaseUrl) && string.IsNullOrWhiteSpace(_options.Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain or Maxio:BaseUrl must be configured.");
        var url = string.IsNullOrWhiteSpace(_options.BaseUrl) ? $"https://{_options.Subdomain}.chargify.com" : _options.BaseUrl;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)) ||
            !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment) || !string.IsNullOrEmpty(uri.UserInfo))
            throw new InvalidOperationException("Maxio:BaseUrl must be an HTTPS URL without credentials, query or fragment (HTTP is permitted for loopback testing).");
        _baseUrl = url.TrimEnd('/');
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(_options.ApiKey + ":X")));
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _http.Timeout = TimeSpan.FromSeconds(30);
    }

    private async Task<JsonElement?> Send(HttpMethod method, string path, object? body, bool notFoundIsNull, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, _baseUrl + "/" + path);
        if (body != null) request.Content = JsonContent.Create(body);
        try
        {
            using var response = await _http.SendAsync(request, ct);
            if (notFoundIsNull && response.StatusCode == HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode) throw new MaxioException(response.StatusCode);
            using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            return doc.RootElement.Clone();
        }
        catch (HttpRequestException) { throw new MaxioException(); }
        catch (JsonException) { throw new MaxioException(); }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested) { throw new MaxioException(); }
    }

    private static string? String(JsonElement obj, string name) => obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
    private static long? Number(JsonElement obj, string name) => obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt64(out var n) ? n : null;
    private static JsonElement Object(JsonElement obj, string name) => obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Object ? p : default;
    private static string Esc(string value) => Uri.EscapeDataString(value);

    public async Task<List<Plan>> Plans(CancellationToken ct)
    {
        var site = Object((await Send(HttpMethod.Get, "site.json", null, false, ct))!.Value, "site");
        var currency = String(site, "currency");
        var result = new List<Plan>();
        for (var page = 1; ; page++)
        {
            var data = (await Send(HttpMethod.Get, $"product_families/handle:{Esc(_options.ProductFamilyHandle!)}/products.json?page={page}&per_page=200", null, false, ct))!.Value;
            if (data.ValueKind != JsonValueKind.Array) throw new MaxioException();
            foreach (var item in data.EnumerateArray())
            {
                var p = Object(item, "product");
                var handle = String(p, "handle");
                if (handle == null || String(p, "archived_at") != null) continue;
                result.Add(new Plan(handle, String(p, "name") ?? handle, Number(p, "price_in_cents"), currency,
                    (int?)Number(p, "interval"), String(p, "interval_unit"),
                    p.TryGetProperty("require_credit_card", out var cc) && cc.ValueKind == JsonValueKind.True));
            }
            if (data.GetArrayLength() < 200) break;
        }
        return result;
    }

    public async Task<long?> FindCustomer(string reference, CancellationToken ct)
    {
        var data = await Send(HttpMethod.Get, $"customers/lookup.json?reference={Esc(reference)}", null, true, ct);
        return data == null ? null : Number(Object(data.Value, "customer"), "id") ?? throw new MaxioException();
    }

    public async Task<long> EnsureCustomer(string reference, string email, CancellationToken ct)
    {
        var existing = await FindCustomer(reference, ct);
        if (existing != null) return existing.Value;
        try
        {
            var body = new { customer = new { first_name = email, last_name = "Customer", email, reference }, uniqueness_token = Guid.NewGuid().ToString() };
            var result = (await Send(HttpMethod.Post, "customers.json", body, false, ct))!.Value;
            return Number(Object(result, "customer"), "id") ?? throw new MaxioException();
        }
        catch (MaxioException)
        {
            // References are unique in Maxio, so a concurrent create or lost response is recoverable.
            var recovered = await FindCustomer(reference, ct);
            if (recovered != null) return recovered.Value;
            throw;
        }
    }

    private static SubscriptionView MapSubscription(JsonElement s)
    {
        var product = Object(s, "product");
        var date = DateTimeOffset.TryParse(String(s, "current_period_ends_at"), out var parsed) ? parsed : (DateTimeOffset?)null;
        return new SubscriptionView(Number(s, "id") ?? throw new MaxioException(), String(product, "handle"), String(product, "name"),
            Number(s, "product_price_in_cents"), String(s, "currency"), String(s, "state"), date, String(s, "payment_collection_method"));
    }

    public async Task<SubscriptionView?> FindSubscription(string reference, long customerId, CancellationToken ct)
    {
        var data = await Send(HttpMethod.Get, $"subscriptions/lookup.json?reference={Esc(reference)}", null, true, ct);
        if (data == null) return null;
        var sub = Object(data.Value, "subscription");
        if (Number(Object(sub, "customer"), "id") != customerId) throw new MaxioException();
        return MapSubscription(sub);
    }

    public async Task<string> InvoiceCollectionMethod(CancellationToken ct)
    {
        var site = Object((await Send(HttpMethod.Get, "site.json", null, false, ct))!.Value, "site");
        if (site.ValueKind != JsonValueKind.Object || !site.TryGetProperty("relationship_invoicing_enabled", out var enabled) ||
            (enabled.ValueKind != JsonValueKind.True && enabled.ValueKind != JsonValueKind.False)) throw new MaxioException();
        return enabled.GetBoolean() ? "remittance" : "invoice";
    }

    public async Task<SubscriptionView> CreateSubscription(string reference, long customerId, string handle, string collection, CancellationToken ct)
    {
        var body = new { subscription = new { customer_id = customerId, product_handle = handle, reference, payment_collection_method = collection }, uniqueness_token = Guid.NewGuid().ToString() };
        var data = (await Send(HttpMethod.Post, "subscriptions.json", body, false, ct))!.Value;
        var sub = Object(data, "subscription");
        if (Number(Object(sub, "customer"), "id") != customerId) throw new MaxioException();
        return MapSubscription(sub);
    }

    public async Task<List<SubscriptionView>> CustomerSubscriptions(long customerId, CancellationToken ct)
    {
        var result = new List<SubscriptionView>();
        for (var page = 1; ; page++)
        {
            var data = (await Send(HttpMethod.Get, $"subscriptions.json?customer_id={customerId}&page={page}&per_page=200", null, false, ct))!.Value;
            if (data.ValueKind != JsonValueKind.Array) throw new MaxioException();
            foreach (var item in data.EnumerateArray())
            {
                var sub = Object(item, "subscription");
                if (Number(Object(sub, "customer"), "id") != customerId) throw new MaxioException();
                result.Add(MapSubscription(sub));
            }
            if (data.GetArrayLength() < 200) break;
        }
        return result;
    }
}

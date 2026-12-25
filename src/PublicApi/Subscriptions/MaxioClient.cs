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

public sealed class MaxioOptions
{
    public string ApiKey { get; set; } = "";
    public string Subdomain { get; set; } = "";
    public string ProductFamilyHandle { get; set; } = "";
    public string? BaseUrl { get; set; }
}

public sealed class MaxioException : Exception
{
    public HttpStatusCode StatusCode { get; }
    public MaxioException(HttpStatusCode statusCode) : base("Maxio request failed.") => StatusCode = statusCode;
}

public record SubscriptionPlan(string Handle, string Name, string? Description, long PriceInCents, string Currency, int Interval, string IntervalUnit);
public record SubscriptionView(long Id, string? PlanHandle, string? PlanName, long PriceInCents, string? Currency, string State, DateTimeOffset? NextBillingDate, string? CollectionMethod);

// Contract: maxio-spec/maxio/openapi.yaml and the schemas it references.
public sealed class MaxioClient
{
    private readonly HttpClient _http;
    private readonly MaxioOptions _options;
    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options)
    {
        _http = http;
        _options = options.Value;
        if (string.IsNullOrWhiteSpace(_options.ApiKey) || string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
            throw new InvalidOperationException("Maxio configuration is incomplete.");
        string address = string.IsNullOrWhiteSpace(_options.BaseUrl) ? $"https://{_options.Subdomain}.chargify.com" : _options.BaseUrl;
        if (string.IsNullOrWhiteSpace(_options.BaseUrl) && (string.IsNullOrWhiteSpace(_options.Subdomain) || _options.Subdomain.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-')))
            throw new InvalidOperationException("Maxio subdomain is invalid.");
        if (!Uri.TryCreate(address.EndsWith('/') ? address : address + "/", UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && !uri.IsLoopback) || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            throw new InvalidOperationException("Maxio base URL is invalid.");
        _http.BaseAddress = uri;
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(_options.ApiKey + ":x")));
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _http.Timeout = TimeSpan.FromSeconds(30);
    }

    private async Task<JsonElement?> SendAsync(HttpMethod method, string path, object? body, bool allowNotFound, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body != null) request.Content = JsonContent.Create(body);
        using var response = await _http.SendAsync(request, ct);
        if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode) throw new MaxioException(response.StatusCode);
        using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        return doc.RootElement.Clone();
    }

    private static string? Text(JsonElement element, string name) => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static long Number(JsonElement element, string name) => element.GetProperty(name).GetInt64();
    private static DateTimeOffset? Date(JsonElement element, string name) => DateTimeOffset.TryParse(Text(element, name), out var value) ? value : null;
    private static string Escape(string value) => Uri.EscapeDataString(value);
    private static SubscriptionView View(JsonElement value)
    {
        var subscription = value.GetProperty("subscription");
        var product = subscription.GetProperty("product");
        return new SubscriptionView(Number(subscription, "id"), product.ValueKind == JsonValueKind.Object ? Text(product, "handle") : null,
            product.ValueKind == JsonValueKind.Object ? Text(product, "name") : null, Number(subscription, "product_price_in_cents"),
            Text(subscription, "currency"), Text(subscription, "state") ?? "unknown", Date(subscription, "current_period_ends_at"), Text(subscription, "payment_collection_method"));
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> PlansAsync(CancellationToken ct)
    {
        var site = (await SendAsync(HttpMethod.Get, "site.json", null, false, ct))!.Value.GetProperty("site");
        string currency = Text(site, "currency") ?? throw new JsonException("Missing site currency.");
        var result = new List<SubscriptionPlan>();
        // List Products has documented pagination; filter by family handle, not numeric IDs.
        for (int page = 1; ; page++)
        {
            var array = (await SendAsync(HttpMethod.Get, $"products.json?per_page=200&page={page}", null, false, ct))!.Value;
            foreach (var wrapper in array.EnumerateArray())
            {
                var p = wrapper.GetProperty("product");
                if (!p.TryGetProperty("product_family", out var family) || family.ValueKind != JsonValueKind.Object || Text(family, "handle") != _options.ProductFamilyHandle || Text(p, "archived_at") != null) continue;
                var handle = Text(p, "handle");
                if (string.IsNullOrWhiteSpace(handle)) continue;
                result.Add(new SubscriptionPlan(handle, Text(p, "name") ?? handle, Text(p, "description"), Number(p, "price_in_cents"), currency, (int)Number(p, "interval"), Text(p, "interval_unit") ?? ""));
            }
            if (array.GetArrayLength() < 200) break;
        }
        return result;
    }

    public async Task<long?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var response = await SendAsync(HttpMethod.Get, "customers/lookup.json?reference=" + Escape(reference), null, true, ct);
        return response == null ? null : Number(response.Value.GetProperty("customer"), "id");
    }
    public async Task<long> EnsureCustomerAsync(string reference, string email, CancellationToken ct)
    {
        var existing = await FindCustomerAsync(reference, ct);
        if (existing.HasValue) return existing.Value;
        try
        {
            var response = await SendAsync(HttpMethod.Post, "customers.json", new { customer = new { first_name = email.Split('@')[0], last_name = "Customer", email, reference } }, false, ct);
            return Number(response!.Value.GetProperty("customer"), "id");
        }
        catch (MaxioException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            var customer = await FindCustomerAsync(reference, ct);
            if (customer.HasValue) return customer.Value;
            throw;
        }
    }
    public async Task<SubscriptionView?> FindSubscriptionAsync(string reference, CancellationToken ct)
    {
        var response = await SendAsync(HttpMethod.Get, "subscriptions/lookup.json?reference=" + Escape(reference), null, true, ct);
        return response == null ? null : View(response.Value);
    }
    public async Task<SubscriptionView> CreateSubscriptionAsync(long customerId, string handle, string reference, CancellationToken ct)
    {
        var response = await SendAsync(HttpMethod.Post, "subscriptions.json", new { subscription = new { customer_id = customerId, product_handle = handle, reference, payment_collection_method = "remittance" } }, false, ct);
        return View(response!.Value);
    }
    public async Task<IReadOnlyList<SubscriptionView>> CustomerSubscriptionsAsync(long customerId, CancellationToken ct)
    {
        var response = (await SendAsync(HttpMethod.Get, $"customers/{customerId}/subscriptions.json", null, false, ct))!.Value;
        return response.EnumerateArray().Select(View).ToArray();
    }
}

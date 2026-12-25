using System;
using System.Collections.Generic;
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

public record SubscriptionPlan(string Handle, string Name, string? Description, long PriceInCents, string Currency, int Interval, string IntervalUnit);
public record SubscriptionView(long Id, string? ProductHandle, string? ProductName, long PriceInCents, string? Currency, string State, DateTimeOffset? NextBillingDate, string? PaymentCollectionMethod);

public class MaxioException : Exception
{
    public HttpStatusCode? StatusCode { get; }
    public MaxioException(HttpStatusCode? statusCode = null) : base("The billing service could not complete the request.") => StatusCode = statusCode;
}

// The paths, authentication and payloads here follow maxio-spec/maxio/openapi.yaml.
public class MaxioClient
{
    private readonly HttpClient _http;
    private readonly MaxioOptions _options;

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options)
    {
        _http = http;
        _options = options.Value;
    }

    private async Task<JsonElement?> SendAsync(HttpMethod method, string path, object? body, bool allowNotFound, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_options.ApiKey) || string.IsNullOrWhiteSpace(_options.ProductFamilyHandle) ||
            (string.IsNullOrWhiteSpace(_options.BaseUrl) && string.IsNullOrWhiteSpace(_options.Subdomain)))
            throw new MaxioException();
        var baseUrl = string.IsNullOrWhiteSpace(_options.BaseUrl) ? $"https://{_options.Subdomain}.chargify.com" : _options.BaseUrl;
        if (!Uri.TryCreate(baseUrl!.TrimEnd('/') + "/" + path, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)) throw new MaxioException();
        using var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(_options.ApiKey + ":x")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body != null) request.Content = JsonContent.Create(body);
        try
        {
            using var response = await _http.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.NotFound && allowNotFound) return null;
            if (!response.IsSuccessStatusCode) throw new MaxioException(response.StatusCode);
            using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            return doc.RootElement.Clone();
        }
        catch (HttpRequestException) { throw new MaxioException(); }
        catch (JsonException) { throw new MaxioException(); }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested) { throw new MaxioException(); }
    }

    private static string Escape(string value) => Uri.EscapeDataString(value);
    private static string? String(JsonElement element, string key) => element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static long Number(JsonElement element, string key) => element.GetProperty(key).GetInt64();

    public async Task<IReadOnlyList<SubscriptionPlan>> PlansAsync(CancellationToken ct)
    {
        var site = (await SendAsync(HttpMethod.Get, "site.json", null, false, ct))!.Value.GetProperty("site");
        var currency = String(site, "currency") ?? throw new MaxioException();
        var plans = new List<SubscriptionPlan>();
        for (var page = 1; ; page++)
        {
            var data = (await SendAsync(HttpMethod.Get, $"product_families/handle:{Escape(_options.ProductFamilyHandle)}/products.json?page={page}&per_page=200", null, false, ct))!.Value;
            foreach (var item in data.EnumerateArray())
            {
                var p = item.GetProperty("product");
                var handle = String(p, "handle");
                if (handle == null || String(p, "archived_at") != null) continue;
                plans.Add(new SubscriptionPlan(handle, String(p, "name") ?? "", String(p, "description"), Number(p, "price_in_cents"), currency, (int)Number(p, "interval"), String(p, "interval_unit") ?? ""));
            }
            if (data.GetArrayLength() < 200) break;
        }
        return plans;
    }

    public async Task<long?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var result = await SendAsync(HttpMethod.Get, "customers/lookup.json?reference=" + Escape(reference), null, true, ct);
        return result == null ? null : Number(result.Value.GetProperty("customer"), "id");
    }

    public async Task<long> EnsureCustomerAsync(string reference, string email, CancellationToken ct)
    {
        var existing = await FindCustomerAsync(reference, ct);
        if (existing != null) return existing.Value;
        try
        {
            var result = await SendAsync(HttpMethod.Post, "customers.json", new { customer = new { first_name = "eShop", last_name = "Shopper", email, reference } }, false, ct);
            return Number(result!.Value.GetProperty("customer"), "id");
        }
        catch (MaxioException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            // A concurrent request may have created the unique customer reference.
            var customer = await FindCustomerAsync(reference, ct);
            if (customer != null) return customer.Value;
            throw;
        }
    }

    public async Task<SubscriptionView?> FindSubscriptionAsync(Guid reference, CancellationToken ct)
    {
        var result = await SendAsync(HttpMethod.Get, "subscriptions/lookup.json?reference=" + Escape(reference.ToString()), null, true, ct);
        return result == null ? null : MapSubscription(result.Value.GetProperty("subscription"));
    }

    public async Task<string> CollectionMethodAsync(CancellationToken ct)
    {
        var site = (await SendAsync(HttpMethod.Get, "site.json", null, false, ct))!.Value.GetProperty("site");
        return site.TryGetProperty("relationship_invoicing_enabled", out var enabled) && enabled.ValueKind == JsonValueKind.True
            ? "remittance" : "invoice";
    }

    public async Task<SubscriptionView> CreateSubscriptionAsync(long customerId, string productHandle, Guid reference, string collectionMethod, CancellationToken ct)
    {
        var result = await SendAsync(HttpMethod.Post, "subscriptions.json", new { subscription = new { customer_id = customerId, product_handle = productHandle, reference = reference.ToString(), payment_collection_method = collectionMethod } }, false, ct);
        return MapSubscription(result!.Value.GetProperty("subscription"));
    }

    public async Task<IReadOnlyList<SubscriptionView>> CustomerSubscriptionsAsync(long customerId, CancellationToken ct)
    {
        var result = (await SendAsync(HttpMethod.Get, $"customers/{customerId}/subscriptions.json", null, false, ct))!.Value;
        var subscriptions = new List<SubscriptionView>();
        foreach (var item in result.EnumerateArray()) subscriptions.Add(MapSubscription(item.GetProperty("subscription")));
        return subscriptions;
    }

    private static SubscriptionView MapSubscription(JsonElement s)
    {
        var product = s.TryGetProperty("product", out var p) && p.ValueKind == JsonValueKind.Object ? p : default;
        var date = String(s, "current_period_ends_at");
        return new SubscriptionView(Number(s, "id"), product.ValueKind == JsonValueKind.Object ? String(product, "handle") : null,
            product.ValueKind == JsonValueKind.Object ? String(product, "name") : null, Number(s, "product_price_in_cents"),
            String(s, "currency"), String(s, "state") ?? "", DateTimeOffset.TryParse(date, out var parsed) ? parsed : null, String(s, "payment_collection_method"));
    }
}

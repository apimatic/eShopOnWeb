using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public record SubscriptionPlan(string Handle, string Name, long PriceInCents, string Currency, int Interval, string IntervalUnit,
    string PaymentCollectionMethod, long? InitialChargeInCents, long? TrialPriceInCents, int? TrialInterval, string? TrialIntervalUnit, bool? Taxable);
public record SubscriptionView(long Id, string? PlanHandle, string? PlanName, long PriceInCents, string Currency, string State, DateTimeOffset? NextBillingDate, string? PaymentCollectionMethod);
public record MaxioSite(string Currency, string PaymentCollectionMethod);

public class MaxioException : Exception
{
    public MaxioException(string message) : base(message) { }
}

public class MaxioClient
{
    private readonly HttpClient _http;
    private readonly MaxioOptions _options;

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options)
    {
        _http = http;
        _options = options.Value;
        if (string.IsNullOrWhiteSpace(_options.ApiKey) || string.IsNullOrWhiteSpace(_options.ProductFamilyHandle) ||
            (string.IsNullOrWhiteSpace(_options.BaseUrl) && string.IsNullOrWhiteSpace(_options.Subdomain)))
            throw new MaxioException("Maxio is not configured.");
        var address = string.IsNullOrWhiteSpace(_options.BaseUrl) ? $"https://{_options.Subdomain}.chargify.com/" : _options.BaseUrl;
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)) || !string.IsNullOrEmpty(uri.UserInfo))
            throw new MaxioException("Maxio base URL must use HTTPS (or HTTP on loopback) and must not contain credentials.");
        // Relative endpoint paths preserve a configured base path, including when the override has no trailing slash.
        _http.BaseAddress = new Uri(address.EndsWith('/') ? address : address + "/");
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(_options.ApiKey + ":X")));
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _http.Timeout = TimeSpan.FromSeconds(30);
    }

    private async Task<JsonNode?> SendAsync(HttpMethod method, string path, object? body, bool allowNotFound, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body != null) request.Content = JsonContent.Create(body);
        using var response = await _http.SendAsync(request, ct);
        if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode) throw new MaxioException($"Maxio returned HTTP {(int)response.StatusCode}.");
        return JsonNode.Parse(await response.Content.ReadAsStringAsync(ct)) ?? throw new MaxioException("Maxio returned an empty response.");
    }

    public async Task<MaxioSite> SiteAsync(CancellationToken ct)
    {
        var site = await SendAsync(HttpMethod.Get, "site.json", null, false, ct);
        var data = site?["site"];
        var currency = data?["currency"]?.GetValue<string>() ?? throw new MaxioException("Maxio did not return a site currency.");
        var relationshipInvoicing = data?["relationship_invoicing_enabled"]?.GetValue<bool>() ?? throw new MaxioException("Maxio did not return the site invoicing architecture.");
        return new MaxioSite(currency, relationshipInvoicing ? "remittance" : "invoice");
    }

    public async Task<List<SubscriptionPlan>> PlansAsync(CancellationToken ct)
    {
        var site = await SiteAsync(ct);
        var result = new List<SubscriptionPlan>();
        for (var page = 1; ; page++)
        {
            var path = $"product_families/handle:{Uri.EscapeDataString(_options.ProductFamilyHandle!)}/products.json?per_page=200&page={page}";
            var products = await SendAsync(HttpMethod.Get, path, null, false, ct) as JsonArray ?? throw new MaxioException("Invalid Maxio product list.");
            foreach (var item in products)
            {
                var p = item?["product"];
                var handle = p?["handle"]?.GetValue<string>();
                if (p == null || string.IsNullOrWhiteSpace(handle) || p["archived_at"] != null || p["require_credit_card"]?.GetValue<bool>() == true) continue;
                result.Add(new SubscriptionPlan(handle, p["name"]!.GetValue<string>(), p["price_in_cents"]!.GetValue<long>(), site.Currency,
                    p["interval"]!.GetValue<int>(), p["interval_unit"]!.GetValue<string>(), site.PaymentCollectionMethod,
                    p["initial_charge_in_cents"]?.GetValue<long>(), p["trial_price_in_cents"]?.GetValue<long>(),
                    p["trial_interval"]?.GetValue<int>(), p["trial_interval_unit"]?.GetValue<string>(), p["taxable"]?.GetValue<bool>()));
            }
            if (products.Count < 200) return result;
        }
    }

    public async Task<long?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var node = await SendAsync(HttpMethod.Get, $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", null, true, ct);
        return node?["customer"]?["id"]?.GetValue<long>();
    }

    public async Task<long> EnsureCustomerAsync(string reference, string email, CancellationToken ct)
    {
        var id = await FindCustomerAsync(reference, ct);
        if (id.HasValue) return id.Value;
        try
        {
            var node = await SendAsync(HttpMethod.Post, "customers.json", new { customer = new { first_name = email, last_name = "Customer", email, reference }, uniqueness_token = Guid.NewGuid().ToString() }, false, ct);
            return node?["customer"]?["id"]?.GetValue<long>() ?? throw new MaxioException("Invalid Maxio customer response.");
        }
        catch (MaxioException)
        {
            // The reference is unique at Maxio; a concurrent create may have won.
            var existing = await FindCustomerAsync(reference, ct);
            if (existing.HasValue) return existing.Value;
            throw;
        }
    }

    public async Task<JsonNode?> FindSubscriptionAsync(string reference, CancellationToken ct)
    {
        var node = await SendAsync(HttpMethod.Get, $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", null, true, ct);
        return node?["subscription"]?.DeepClone();
    }

    public async Task<JsonNode> CreateSubscriptionAsync(long customerId, string productHandle, string reference, string paymentCollectionMethod, CancellationToken ct)
    {
        var node = await SendAsync(HttpMethod.Post, "subscriptions.json", new { subscription = new { customer_id = customerId, product_handle = productHandle, reference, payment_collection_method = paymentCollectionMethod }, uniqueness_token = reference }, false, ct);
        return node?["subscription"]?.DeepClone() ?? throw new MaxioException("Invalid Maxio subscription response.");
    }

    public async Task<List<SubscriptionView>> CustomerSubscriptionsAsync(long customerId, CancellationToken ct)
    {
        var site = await SiteAsync(ct);
        var items = await SendAsync(HttpMethod.Get, $"customers/{customerId}/subscriptions.json", null, false, ct) as JsonArray ?? throw new MaxioException("Invalid Maxio subscription list.");
        var result = new List<SubscriptionView>();
        foreach (var item in items)
            if (item?["subscription"] is JsonNode subscription) result.Add(ToView(subscription, site.Currency));
        return result;
    }

    public static SubscriptionView ToView(JsonNode subscription, string currency) => new(
        subscription["id"]!.GetValue<long>(), subscription["product"]?["handle"]?.GetValue<string>(),
        subscription["product"]?["name"]?.GetValue<string>(), subscription["product_price_in_cents"]!.GetValue<long>(), currency,
        subscription["state"]!.GetValue<string>(), DateTimeOffset.TryParse(subscription["current_period_ends_at"]?.GetValue<string>(), out var date) ? date : null,
        subscription["payment_collection_method"]?.GetValue<string>());
}

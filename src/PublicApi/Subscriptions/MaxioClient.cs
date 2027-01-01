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

public sealed class MaxioException : Exception
{
    public HttpStatusCode? Status { get; }
    public MaxioException(HttpStatusCode? status) : base("The billing service request failed.") => Status = status;
}

// Limit concurrent calls in this process and pause calls after Maxio rate-limits the site.
public sealed class MaxioRequestGate
{
    public SemaphoreSlim Slots { get; } = new(4, 4);
    private long _blockedUntil;
    public bool IsBlocked => DateTime.UtcNow.Ticks < Interlocked.Read(ref _blockedUntil);
    public void Block() => Interlocked.Exchange(ref _blockedUntil, DateTime.UtcNow.AddMinutes(2).Ticks);
}

public sealed class MaxioClient
{
    private readonly HttpClient _http;
    private readonly MaxioOptions _options;
    private readonly MaxioRequestGate _gate;
    public string SiteKey { get; }
    public string Family => _options.ProductFamilyHandle!;

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options, MaxioRequestGate gate)
    {
        _options = options.Value;
        _gate = gate;
        if (string.IsNullOrWhiteSpace(_options.ApiKey) || string.IsNullOrWhiteSpace(_options.ProductFamilyHandle) ||
            (string.IsNullOrWhiteSpace(_options.BaseUrl) && string.IsNullOrWhiteSpace(_options.Subdomain)))
            throw new InvalidOperationException("Maxio configuration is incomplete.");
        var address = string.IsNullOrWhiteSpace(_options.BaseUrl) ? $"https://{_options.Subdomain}.chargify.com/" : _options.BaseUrl;
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)) ||
            !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute HTTPS URL (HTTP is allowed only for localhost).");
        // A trailing slash preserves any path prefix in a custom base address.
        _http = http;
        _http.BaseAddress = new Uri(address.TrimEnd('/') + "/");
        _http.Timeout = TimeSpan.FromSeconds(130);
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(_options.ApiKey + ":X")));
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        SiteKey = _http.BaseAddress.AbsoluteUri;
    }

    private async Task<JsonNode?> SendAsync(HttpMethod method, string path, object? body, bool allowNotFound, CancellationToken ct)
    {
        if (_gate.IsBlocked) throw new MaxioException(HttpStatusCode.TooManyRequests);
        await _gate.Slots.WaitAsync(ct);
        try
        {
            if (_gate.IsBlocked) throw new MaxioException(HttpStatusCode.TooManyRequests);
            using var request = new HttpRequestMessage(method, path);
            if (body != null) request.Content = JsonContent.Create(body);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode == HttpStatusCode.TooManyRequests) _gate.Block();
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode) throw new MaxioException(response.StatusCode);
            try
            {
                await using var stream = await response.Content.ReadAsStreamAsync(ct);
                return await JsonNode.ParseAsync(stream, cancellationToken: ct) ?? throw new MaxioException(response.StatusCode);
            }
            catch (System.Text.Json.JsonException) { throw new MaxioException(response.StatusCode); }
        }
        finally { _gate.Slots.Release(); }
    }

    private static string Esc(string value) => Uri.EscapeDataString(value);
    public async Task<(string Currency, string PaymentMethod)> Site(CancellationToken ct)
    {
        var site = (await SendAsync(HttpMethod.Get, "site.json", null, false, ct))?["site"];
        var currency = site?["currency"]?.GetValue<string>() ?? throw new MaxioException(null);
        var relationshipInvoicing = site?["relationship_invoicing_enabled"]?.GetValue<bool>() ?? false;
        return (currency, relationshipInvoicing ? "remittance" : "invoice");
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> Plans(CancellationToken ct)
    {
        var site = await Site(ct);
        var plans = new List<SubscriptionPlan>();
        for (var page = 1; ; page++)
        {
            var data = await SendAsync(HttpMethod.Get, $"product_families/handle:{Esc(Family)}/products.json?per_page=200&page={page}", null, false, ct);
            if (data is not JsonArray items) throw new MaxioException(null);
            foreach (var item in items)
            {
                var p = item?["product"];
                var handle = p?["handle"]?.GetValue<string>();
                if (p == null || string.IsNullOrWhiteSpace(handle) || p["archived_at"] != null) continue;
                plans.Add(new SubscriptionPlan(handle, p["name"]!.GetValue<string>(), p["price_in_cents"]!.GetValue<long>(), site.Currency,
                    p["interval"]!.GetValue<int>(), p["interval_unit"]!.GetValue<string>(), site.PaymentMethod,
                    p["initial_charge_in_cents"]?.GetValue<long>(), p["trial_price_in_cents"]?.GetValue<long>(),
                    p["trial_interval"]?.GetValue<int>(), p["trial_interval_unit"]?.GetValue<string>(),
                    p["require_credit_card"]?.GetValue<bool>(), p["taxable"]?.GetValue<bool>()));
            }
            if (items.Count < 200) break;
        }
        return plans;
    }

    public async Task<long?> FindCustomer(string reference, CancellationToken ct)
    {
        var result = await SendAsync(HttpMethod.Get, $"customers/lookup.json?reference={Esc(reference)}", null, true, ct);
        return result?["customer"]?["id"]?.GetValue<long>();
    }

    public async Task<long> EnsureCustomer(string reference, string email, CancellationToken ct)
    {
        var id = await FindCustomer(reference, ct);
        if (id.HasValue) return id.Value;
        try
        {
            var name = email.Split('@')[0];
            var result = await SendAsync(HttpMethod.Post, "customers.json", new { customer = new { first_name = name, last_name = "Shopper", email, reference } }, false, ct);
            return result?["customer"]?["id"]?.GetValue<long>() ?? throw new MaxioException(null);
        }
        catch (MaxioException ex) when (ex.Status == HttpStatusCode.UnprocessableEntity)
        {
            var existing = await FindCustomer(reference, ct);
            if (existing.HasValue) return existing.Value;
            throw;
        }
    }

    public async Task<JsonNode?> FindSubscription(string reference, CancellationToken ct) =>
        (await SendAsync(HttpMethod.Get, $"subscriptions/lookup.json?reference={Esc(reference)}", null, true, ct))?["subscription"]?.DeepClone();

    public async Task<JsonNode> CreateSubscription(long customerId, string planHandle, string reference, string paymentMethod, CancellationToken ct)
    {
        var result = await SendAsync(HttpMethod.Post, "subscriptions.json", new
        {
            subscription = new { customer_id = customerId, product_handle = planHandle, reference, payment_collection_method = paymentMethod },
            uniqueness_token = reference
        }, false, ct);
        return result?["subscription"]?.DeepClone() ?? throw new MaxioException(null);
    }

    public async Task<IReadOnlyList<JsonNode>> CustomerSubscriptions(long customerId, CancellationToken ct)
    {
        var result = await SendAsync(HttpMethod.Get, $"customers/{customerId}/subscriptions.json", null, false, ct);
        if (result is not JsonArray items) throw new MaxioException(null);
        var subscriptions = new List<JsonNode>();
        foreach (var item in items)
            if (item?["subscription"] is JsonNode subscription) subscriptions.Add(subscription.DeepClone());
        return subscriptions;
    }

    public static SubscriptionView ToView(JsonNode subscription, string currency)
    {
        var product = subscription["product"];
        return new SubscriptionView(subscription["id"]!.GetValue<long>(), product?["handle"]?.GetValue<string>(),
            product?["name"]?.GetValue<string>(), subscription["product_price_in_cents"]!.GetValue<long>(), currency,
            product?["interval"]?.GetValue<int>(), product?["interval_unit"]?.GetValue<string>(),
            subscription["state"]!.GetValue<string>(), subscription["current_period_ends_at"]?.GetValue<DateTimeOffset>(),
            subscription["payment_collection_method"]?.GetValue<string>());
    }
}

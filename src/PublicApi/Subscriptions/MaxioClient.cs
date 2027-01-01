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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioException : Exception
{
    public HttpStatusCode? StatusCode { get; }
    public MaxioException(HttpStatusCode? statusCode = null) : base("The billing service could not complete the request.") => StatusCode = statusCode;
}

public sealed class MaxioClient
{
    private readonly HttpClient _http;
    private readonly MaxioOptions _settings;
    private readonly ILogger<MaxioClient> _logger;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        _http = http;
        _settings = options.Value;
        _logger = logger;
        if (string.IsNullOrWhiteSpace(_settings.ApiKey) || string.IsNullOrWhiteSpace(_settings.ProductFamilyHandle) ||
            (string.IsNullOrWhiteSpace(_settings.BaseUrl) && string.IsNullOrWhiteSpace(_settings.Subdomain)))
            throw new InvalidOperationException("Maxio configuration is incomplete.");
        var baseUrl = string.IsNullOrWhiteSpace(_settings.BaseUrl) ? $"https://{_settings.Subdomain}.chargify.com" : _settings.BaseUrl;
        _http.BaseAddress = new Uri(baseUrl!.TrimEnd('/') + "/", UriKind.Absolute);
        _http.Timeout = TimeSpan.FromSeconds(30);
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(_settings.ApiKey + ":X")));
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    private async Task<T?> Get<T>(string path, bool allowNotFound, CancellationToken ct)
    {
        try
        {
            using var response = await _http.GetAsync(path, ct);
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound) return default;
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Maxio GET returned HTTP {StatusCode}", (int)response.StatusCode);
                throw new MaxioException(response.StatusCode);
            }
            return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw new MaxioException();
        }
        catch (HttpRequestException) { throw new MaxioException(); }
        catch (JsonException) { throw new MaxioException(); }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested) { throw new MaxioException(); }
    }

    private async Task<T> Post<T>(string path, object body, CancellationToken ct)
    {
        try
        {
            using var response = await _http.PostAsJsonAsync(path, body, Json, ct);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Maxio POST returned HTTP {StatusCode}", (int)response.StatusCode);
                throw new MaxioException(response.StatusCode);
            }
            return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw new MaxioException();
        }
        catch (HttpRequestException) { throw new MaxioException(); }
        catch (JsonException) { throw new MaxioException(); }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested) { throw new MaxioException(); }
    }

    internal async Task<Site> Site(CancellationToken ct)
    {
        var site = (await Get<SiteEnvelope>("site.json", false, ct))!.Site;
        if (site == null || site.RelationshipInvoicingEnabled == null || string.IsNullOrWhiteSpace(site.Currency)) throw new MaxioException();
        return site;
    }

    internal async Task<List<Product>> Products(CancellationToken ct)
    {
        var products = new List<Product>();
        for (int page = 1; ; page++)
        {
            var path = $"product_families/handle:{Uri.EscapeDataString(_settings.ProductFamilyHandle)}/products.json?per_page=200&page={page}";
            var result = (await Get<List<ProductEnvelope>>(path, false, ct))!;
            foreach (var item in result) products.Add(item.Product);
            if (result.Count < 200) return products;
        }
    }

    internal async Task<Customer?> FindCustomer(string reference, CancellationToken ct)
        => (await Get<CustomerEnvelope>($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", true, ct))?.Customer;

    internal async Task<Customer> CreateCustomer(string reference, string email, CancellationToken ct)
        => (await Post<CustomerEnvelope>("customers.json", new { customer = new { first_name = email, last_name = "Customer", email, reference } }, ct)).Customer;

    internal async Task<MaxioSubscription?> FindSubscription(string reference, CancellationToken ct)
        => (await Get<SubscriptionEnvelope>($"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", true, ct))?.Subscription;

    internal async Task<MaxioSubscription> ReadSubscription(long id, CancellationToken ct)
        => (await Get<SubscriptionEnvelope>($"subscriptions/{id}.json", false, ct))!.Subscription;

    internal async Task<List<SubscriptionEnvelope>> CustomerSubscriptions(long id, CancellationToken ct)
        => (await Get<List<SubscriptionEnvelope>>($"customers/{id}/subscriptions.json", false, ct))!;

    internal async Task<MaxioSubscription> CreateSubscription(long customerId, string productHandle, string reference, string token, string paymentMethod)
        => (await Post<SubscriptionEnvelope>("subscriptions.json", new { subscription = new { customer_id = customerId, product_handle = productHandle, reference, payment_collection_method = paymentMethod }, uniqueness_token = token }, CancellationToken.None)).Subscription;
}

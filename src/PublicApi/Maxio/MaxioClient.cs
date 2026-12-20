using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed class MaxioClient : IMaxioClient
{
    // OpenAPI 3.1: components.securitySchemes.BasicAuth -> username = API key, password = x.
    private const string BasicAuthPassword = "x";
    private const int MaxPageSize = 200; // per_page maximum declared by the spec
    private const int MaxPages = 10;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _httpClient;
    private readonly ILogger<MaxioClient> _logger;

    public MaxioClient(HttpClient httpClient, IOptions<MaxioSettings> settings, ILogger<MaxioClient> logger)
    {
        _httpClient = httpClient;
        _logger = logger;

        if (httpClient.BaseAddress is null)
        {
            httpClient.BaseAddress = CreateBaseAddress(settings.Value);
        }

        // Set explicitly rather than relying on typed-client factory ordering.
        var basicValue = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{settings.Value.ApiKey}:{BasicAuthPassword}"));
        httpClient.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", basicValue);
        httpClient.DefaultRequestHeaders.Accept.Clear();
        httpClient.DefaultRequestHeaders.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
    }

    /// <summary>
    /// Derives the API base address from <c>Maxio:BaseUrl</c> when present (used verbatim),
    /// otherwise from the subdomain and environment as declared by the spec's
    /// <c>servers</c> / <c>x-server-configuration</c> blocks.
    /// </summary>
    public static Uri CreateBaseAddress(MaxioSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            return new Uri(settings.BaseUrl.TrimEnd('/') + "/", UriKind.Absolute);
        }

        if (string.IsNullOrWhiteSpace(settings.Subdomain))
        {
            throw new MaxioConfigurationException("Maxio:Subdomain is required when Maxio:BaseUrl is not set.");
        }

        var environment = Environment.GetEnvironmentVariable("MAXIO_ENVIRONMENT");
        var hostSuffix = string.Equals(environment, "EU", StringComparison.OrdinalIgnoreCase)
            ? "ebilling.maxio.com"
            : "chargify.com";

        return new Uri($"https://{settings.Subdomain}.{hostSuffix}/", UriKind.Absolute);
    }

    public async Task<string?> ReadSiteCurrencyAsync(CancellationToken cancellationToken)
    {
        // GET /site.json -> Site-Response; used as a currency fallback because Product
        // does not expose a currency field in the spec.
        var envelope = await GetAsync<SiteEnvelope>("site.json", null, cancellationToken);
        return envelope?.Site?.Currency;
    }

    public async Task<IReadOnlyList<MaxioProductFamily>> ListProductFamiliesAsync(CancellationToken cancellationToken)
    {
        var envelopes = await GetListAsync<ProductFamilyEnvelope>("product_families.json", null, cancellationToken);
        return Unwrap<ProductFamilyEnvelope, MaxioProductFamily>(envelopes, x => x.ProductFamily);
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(int productFamilyId, CancellationToken cancellationToken)
    {
        var products = new List<MaxioProduct>();

        for (var page = 1; page <= MaxPages; page++)
        {
            // GET /product_families/{product_family_id}/products.json
            var query = $"page={page}&per_page={MaxPageSize}&include_archived=false";
            var envelopes = await GetListAsync<ProductEnvelope>($"product_families/{productFamilyId}/products.json", query, cancellationToken);
            products.AddRange(Unwrap<ProductEnvelope, MaxioProduct>(envelopes, x => x.Product));

            if (envelopes.Count < MaxPageSize)
            {
                break;
            }
        }

        return products;
    }

    public async Task<MaxioPricePoint?> ReadPricePointAsync(int productId, int pricePointId, CancellationToken cancellationToken)
    {
        // GET /products/{product_id}/price_points/{price_point_id}.json?currency_prices=true
        var envelope = await GetAsync<PricePointEnvelope>(
            $"products/{productId}/price_points/{pricePointId}.json", "currency_prices=true", cancellationToken);
        return envelope?.PricePoint;
    }

    public async Task<MaxioCustomer?> LookupCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        // GET /customers/lookup.json?reference=... (returns a single match; 404 when absent)
        var envelope = await GetAsync<CustomerEnvelope>(
            "customers/lookup.json", $"reference={Uri.EscapeDataString(reference)}", cancellationToken);
        return envelope?.Customer;
    }

    public Task<MaxioCustomer> CreateCustomerAsync(CreateCustomerPayload customer, CancellationToken cancellationToken)
    {
        // POST /customers.json -> Customer-Response (200/201 in practice)
        return PostAsync<CustomerEnvelope, MaxioCustomer>(
            "customers.json", new CreateCustomerRequest { Customer = customer },
            x => x.Customer, cancellationToken);
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken)
    {
        // GET /customers/{customer_id}/subscriptions.json -> bare array of Subscription-Response
        var envelopes = await GetListAsync<SubscriptionEnvelope>($"customers/{customerId}/subscriptions.json", null, cancellationToken);
        return Unwrap<SubscriptionEnvelope, MaxioSubscription>(envelopes, x => x.Subscription);
    }

    public async Task<MaxioSubscription?> LookupSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        // GET /subscriptions/lookup.json?reference=... -> 200 Subscription-Response / 404
        var envelope = await GetAsync<SubscriptionEnvelope>(
            "subscriptions/lookup.json", $"reference={Uri.EscapeDataString(reference)}", cancellationToken);
        return envelope?.Subscription;
    }

    public Task<MaxioSubscription> CreateSubscriptionAsync(CreateSubscriptionPayload subscription, CancellationToken cancellationToken)
    {
        // POST /subscriptions.json -> 201 Subscription-Response; no card needed for these plans.
        return PostAsync<SubscriptionEnvelope, MaxioSubscription>(
            "subscriptions.json", new CreateSubscriptionRequest { Subscription = subscription },
            x => x.Subscription, cancellationToken);
    }

    private async Task<T?> GetAsync<T>(string path, string? query, CancellationToken cancellationToken)
        where T : class
    {
        var requestUri = string.IsNullOrEmpty(query) ? path : $"{path}?{query}";
        using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        EnsureSuccess(response.StatusCode, body, path);
        return Deserialize<T>(body, path);
    }

    private async Task<List<T>> GetListAsync<T>(string path, string? query, CancellationToken cancellationToken)
    {
        var requestUri = string.IsNullOrEmpty(query) ? path : $"{path}?{query}";
        using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        EnsureSuccess(response.StatusCode, body, path);
        return JsonSerializer.Deserialize<List<T>>(body, JsonOptions)
            ?? throw new MaxioApiException(response.StatusCode, body, $"Maxio returned an empty response for {path}.");
    }

    private async Task<TResult> PostAsync<TEnvelope, TResult>(
        string path, object payload, Func<TEnvelope, TResult?> unwrap, CancellationToken cancellationToken)
        where TEnvelope : class
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload, JsonOptions), Encoding.UTF8, "application/json")
        };

        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        EnsureSuccess(response.StatusCode, body, path);
        var envelope = Deserialize<TEnvelope>(body, path);
        return unwrap(envelope)
            ?? throw new MaxioApiException(response.StatusCode, body, $"Maxio response for {path} did not contain the expected object.");
    }

    private static T Deserialize<T>(string body, string path)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(body, JsonOptions)
                ?? throw new JsonException("Response body was 'null'.");
        }
        catch (JsonException ex)
        {
            throw new MaxioApiException(HttpStatusCode.BadGateway, body, $"Maxio returned an invalid response for {path}.", ex);
        }
    }

    private void EnsureSuccess(HttpStatusCode actual, string body, string path)
    {
        var isSuccess = actual is >= HttpStatusCode.OK and < HttpStatusCode.Ambiguous;
        if (isSuccess)
        {
            return;
        }

        _logger.LogWarning("Maxio {Method} {Path} returned {Status}. Response: {Body}", "GET/POST", path, (int)actual, Truncate(body));
        var errorMessage = TryReadErrorList(body) is { Count: > 0 } errors
            ? string.Join("; ", errors)
            : $"Maxio request to {path} failed.";
        throw new MaxioApiException(actual, body, errorMessage);
    }

    private static IReadOnlyList<string>? TryReadErrorList(string body)
    {
        try
        {
            return JsonSerializer.Deserialize<ErrorListResponse>(body, JsonOptions)?.Errors;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Truncate(string value) => value.Length <= 2048 ? value : value[..2048];

    private static IReadOnlyList<T> Unwrap<TEnvelope, T>(IEnumerable<TEnvelope> envelopes, Func<TEnvelope, T?> selector)
        where TEnvelope : class
        where T : class
    {
        var result = new List<T>();
        foreach (var envelope in envelopes)
        {
            if (selector(envelope) is { } item)
            {
                result.Add(item);
            }
        }

        return result;
    }
}

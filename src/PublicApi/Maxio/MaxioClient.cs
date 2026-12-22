using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// HTTP client for the Maxio Advanced Billing REST API.
///
/// Verified contract (Maxio developer portal + live sandbox):
///  - Auth: HTTP Basic, username = API key, password = literal "x".
///  - JSON is requested via the Accept header; list endpoints take ?page/&per_page= (max 200).
///  - GET  /site.json                                        -> {"site":{"currency":...}}
///  - GET  /product_families/handle:{handle}/products.json    -> [{"product":{...}}]
///  - GET  /customers/lookup.json?reference={reference}       -> {"customer":{...}} or 404
///  - POST /customers.json                                    -> {"customer":{...}} (reference must be unique)
///  - GET  /customers/{id}/subscriptions.json                 -> [{"subscription":{...}}]
///  - POST /subscriptions.json                                -> 201 {"subscription":{...}}
/// Errors come back as {"errors":["..."]} with 422 (validation) and 401/403 (auth).
/// </summary>
public class MaxioClient : IMaxioClient
{
    private const string SiteCurrencyCacheKey = "maxio:site:currency";
    private static readonly TimeSpan SiteCurrencyCacheDuration = TimeSpan.FromHours(6);
    private const int MaxPerPage = 200;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly ILogger<MaxioClient> _logger;
    private readonly IMemoryCache _cache;
    private readonly MaxioOptions _options;

    public MaxioClient(HttpClient httpClient, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger, IMemoryCache cache)
    {
        _options = options.Value;
        _logger = logger;
        _cache = cache;

        if (string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            throw new InvalidOperationException(
                "The Maxio integration is not configured. Set Maxio:ApiKey in configuration or user-secrets.");
        }

        httpClient.BaseAddress = new Uri(_options.ResolveBaseUrl());
        httpClient.Timeout = TimeSpan.FromSeconds(30);
        httpClient.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        // Maxio expects Basic auth with the API key as username and the literal "x" as password.
        var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_options.ApiKey}:x"));
        httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);

        _httpClient = httpClient;
    }

    public async Task<string?> GetSiteCurrencyAsync(CancellationToken cancellationToken = default)
    {
        return await _cache.GetOrCreateAsync(SiteCurrencyCacheKey, async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = SiteCurrencyCacheDuration;
            try
            {
                var site = await SendAndDeserializeAsync<MaxioSiteEnvelope>(HttpMethod.Get, "site.json", body: null, cancellationToken);
                return site?.Site?.Currency;
            }
            catch (MaxioApiException ex)
            {
                _logger.LogWarning(ex, "Maxio: failed to read site info; currency will be unavailable.");
                return null;
            }
        });
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(string productFamilyHandle, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(productFamilyHandle))
        {
            throw new InvalidOperationException("A product family handle is required to list subscription plans.");
        }

        // The path parameter accepts either the numeric id or the handle prefixed with "handle:".
        var uri = $"product_families/handle:{Uri.EscapeDataString(productFamilyHandle)}/products.json?per_page={MaxPerPage}";
        var envelopes = await SendAndDeserializeAsync<List<MaxioProductEnvelope>>(HttpMethod.Get, uri, body: null, cancellationToken);

        var products = new List<MaxioProduct>();
        if (envelopes != null)
        {
            foreach (var envelope in envelopes)
            {
                if (envelope?.Product != null)
                {
                    products.Add(envelope.Product);
                }
            }
        }

        return products;
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(reference))
        {
            throw new ArgumentException("A customer reference is required.", nameof(reference));
        }

        var uri = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        try
        {
            var envelope = await SendAndDeserializeAsync<MaxioCustomerEnvelope>(HttpMethod.Get, uri, body: null, cancellationToken);
            return envelope?.Customer;
        }
        catch (MaxioApiException ex) when (ex.StatusCode == Status404NotFound)
        {
            // No customer exists for this reference yet — not an error for callers.
            return null;
        }
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(NewMaxioCustomer customer, CancellationToken cancellationToken = default)
    {
        var envelope = await SendAndDeserializeAsync<MaxioCustomerEnvelope>(
            HttpMethod.Post, "customers.json", new { customer }, cancellationToken);

        return envelope?.Customer ?? throw new MaxioApiException(500, "Maxio returned an empty customer response.");
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        var envelopes = await SendAndDeserializeAsync<List<MaxioSubscriptionEnvelope>>(
            HttpMethod.Get, $"customers/{customerId}/subscriptions.json", body: null, cancellationToken);

        var subscriptions = new List<MaxioSubscription>();
        if (envelopes != null)
        {
            foreach (var envelope in envelopes)
            {
                if (envelope?.Subscription != null)
                {
                    subscriptions.Add(envelope.Subscription);
                }
            }
        }

        return subscriptions;
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(NewMaxioSubscription subscription, CancellationToken cancellationToken = default)
    {
        var envelope = await SendAndDeserializeAsync<MaxioSubscriptionEnvelope>(
            HttpMethod.Post, "subscriptions.json", new { subscription }, cancellationToken);

        return envelope?.Subscription ?? throw new MaxioApiException(500, "Maxio returned an empty subscription response.");
    }

    private const int Status404NotFound = 404;

    private async Task<T?> SendAndDeserializeAsync<T>(HttpMethod method, string uri, object? body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, uri);
        if (body != null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body, body.GetType(), JsonOptions), Encoding.UTF8, "application/json");
        }

        using var response = await _httpClient.SendAsync(request, cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            var errorBody = await SafeReadBodyAsync(response, cancellationToken);
            var errors = ExtractErrors(errorBody);
            _logger.LogWarning("Maxio API {Method} {Uri} failed with {StatusCode}: {Errors}",
                method, uri, (int)response.StatusCode, errors.Count > 0 ? string.Join("; ", errors) : errorBody);
            throw new MaxioApiException((int)response.StatusCode, errorBody, errors);
        }

        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(json))
        {
            return default;
        }

        return JsonSerializer.Deserialize<T>(json, JsonOptions);
    }

    private static async Task<string> SafeReadBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            return await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (HttpRequestException)
        {
            return string.Empty;
        }
    }

    private static IReadOnlyList<string> ExtractErrors(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return Array.Empty<string>();
        }

        try
        {
            var envelope = JsonSerializer.Deserialize<MaxioErrorEnvelope>(body, JsonOptions);
            if (envelope?.Errors is { Length: > 0 })
            {
                return envelope.Errors;
            }
        }
        catch (JsonException)
        {
            // Fall through to the raw body below.
        }

        return new[] { body.Length > 500 ? body.Substring(0, 500) : body };
    }
}
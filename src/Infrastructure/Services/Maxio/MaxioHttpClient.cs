using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Services.Maxio;

/// <summary>
/// Thin transport-level client for the Maxio (Advanced Billing) REST API.
///
/// Contract verified against the live Maxio sandbox API and official Maxio documentation:
///  - Base address: https://{Subdomain}.chargify.com, or the verbatim Maxio:BaseUrl override.
///  - Auth: HTTP Basic with the API key as the user name and "x" as the password.
///  - Errors: non-2xx responses carry {"errors":[...]} / {"errors":"..."} / {"error":"..."}.
///  - Pagination: /products.json honors per_page (max useful 200) and page; the product
///    families list returns all families in a single response (pagination params ignored).
/// </summary>
public sealed class MaxioHttpClient
{
    /// <summary>Name of the registered HttpClient used for Maxio calls.</summary>
    public const string HttpClientName = "maxio";

    /// <summary>Basic-auth password placeholder required by Maxio (the API key is the user name).</summary>
    private const string BasicAuthPassword = "x";

    private const int ProductsPageSize = 200;
    private const int MaxProductPages = 25;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IOptions<MaxioSettings> _settings;
    private readonly ILogger<MaxioHttpClient> _logger;

    public MaxioHttpClient(IHttpClientFactory httpClientFactory, IOptions<MaxioSettings> settings, ILogger<MaxioHttpClient> logger)
    {
        _httpClientFactory = httpClientFactory;
        _settings = settings;
        _logger = logger;
    }

    /// <summary>Lists all product families on the site (single response; Maxio ignores paging here).</summary>
    public async Task<IReadOnlyList<MaxioProductFamilyDto>> ListProductFamiliesAsync(CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(HttpMethod.Get, "product_families.json", body: null, cancellationToken);
        var envelopes = await DeserializeAsync<List<MaxioProductFamilyEnvelope>>(response, cancellationToken);
        return Unwrap(envelopes, envelope => envelope.ProductFamily);
    }

    /// <summary>
    /// Lists the products (plans) of a product family, following pagination. Archived products
    /// are included; callers filter them.
    /// </summary>
    public async Task<IReadOnlyList<MaxioProductDto>> ListProductsForFamilyAsync(long productFamilyId, CancellationToken cancellationToken = default)
    {
        var results = new List<MaxioProductDto>();
        for (var page = 1; page <= MaxProductPages; page++)
        {
            var path = $"products.json?product_family_id={productFamilyId}&per_page={ProductsPageSize}&page={page}";
            using var response = await SendAsync(HttpMethod.Get, path, body: null, cancellationToken);
            var envelopes = await DeserializeAsync<List<MaxioProductEnvelope>>(response, cancellationToken);
            var batch = Unwrap(envelopes, envelope => envelope.Product);
            results.AddRange(batch);
            if (batch.Count < ProductsPageSize)
            {
                break;
            }
        }
        return results;
    }

    /// <summary>
    /// Reads a customer by their unique Maxio reference, or returns null when no such customer
    /// exists (Maxio answers 404 with an empty body).
    /// </summary>
    public async Task<MaxioCustomerDto?> GetCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var path = $"customers.json?reference={Uri.EscapeDataString(reference)}";
        using var response = await SendAsync(HttpMethod.Get, path, body: null, cancellationToken, allowNotFound: true);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        var envelope = await DeserializeAsync<MaxioCustomerEnvelope>(response, cancellationToken);
        return envelope.Customer;
    }

    /// <summary>
    /// Creates a customer. Maxio enforces uniqueness of the reference and requires non-blank
    /// first/last names; violations come back as 422 with an "errors" array.
    /// </summary>
    public async Task<MaxioCustomerDto> CreateCustomerAsync(MaxioNewCustomer customer, CancellationToken cancellationToken = default)
    {
        var body = new MaxioCreateCustomerEnvelope { Customer = customer };
        using var response = await SendAsync(HttpMethod.Post, "customers.json", body, cancellationToken);
        var envelope = await DeserializeAsync<MaxioCustomerEnvelope>(response, cancellationToken);
        return envelope.Customer ?? throw new MaxioApiException((int)response.StatusCode, new[] { "Maxio returned no customer for the create-customer response." });
    }

    /// <summary>Lists every subscription of a customer (any state).</summary>
    public async Task<IReadOnlyList<MaxioSubscriptionDto>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(HttpMethod.Get, $"customers/{customerId}/subscriptions.json", body: null, cancellationToken);
        var envelopes = await DeserializeAsync<List<MaxioSubscriptionEnvelope>>(response, cancellationToken);
        return Unwrap(envelopes, envelope => envelope.Subscription);
    }

    /// <summary>
    /// Creates a subscription for an existing customer and product. Returns the created
    /// subscription (HTTP 201 from Maxio).
    /// </summary>
    public async Task<MaxioSubscriptionDto> CreateSubscriptionAsync(MaxioNewSubscription subscription, CancellationToken cancellationToken = default)
    {
        var body = new MaxioCreateSubscriptionEnvelope { Subscription = subscription };
        using var response = await SendAsync(HttpMethod.Post, "subscriptions.json", body, cancellationToken);
        var envelope = await DeserializeAsync<MaxioSubscriptionEnvelope>(response, cancellationToken);
        return envelope.Subscription ?? throw new MaxioApiException((int)response.StatusCode, new[] { "Maxio returned no subscription for the create-subscription response." });
    }

    /// <summary>Reads site-level information (used for the site currency).</summary>
    public async Task<MaxioSiteDto> GetSiteAsync(CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(HttpMethod.Get, "site.json", body: null, cancellationToken);
        var envelope = await DeserializeAsync<MaxioSiteEnvelope>(response, cancellationToken);
        return envelope.Site ?? throw new MaxioApiException((int)response.StatusCode, new[] { "Maxio returned no site for the site response." });
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string path,
        object? body,
        CancellationToken cancellationToken,
        bool allowNotFound = false)
    {
        var baseAddress = ResolveBaseAddress();
        var apiKey = RequireApiKey();

        using var request = new HttpRequestMessage(method, new Uri(new Uri(baseAddress), path));
        var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{apiKey}:{BasicAuthPassword}"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);

        if (body is not null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body, JsonOptions), Encoding.UTF8, "application/json");
        }

        // CreateClient is cheap (handlers are pooled by the factory); the returned client
        // must not be disposed, or it would dispose the shared handler.
        var httpClient = _httpClientFactory.CreateClient(HttpClientName);

        HttpResponseMessage response;
        try
        {
            response = await httpClient.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            throw new MaxioApiException(0, new[] { $"Maxio API request failed: {ex.Message}" }, ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MaxioApiException(0, new[] { "Maxio API request timed out." }, ex);
        }

        if (!response.IsSuccessStatusCode && !(allowNotFound && response.StatusCode == HttpStatusCode.NotFound))
        {
            var errorBody = await SafeReadContentAsync(response, cancellationToken);
            response.Dispose();
            _logger.LogWarning("Maxio API {Method} {Path} failed with {StatusCode}: {ErrorBody}", method.Method, path, (int)response.StatusCode, errorBody);
            throw new MaxioApiException((int)response.StatusCode, ExtractErrors(response.StatusCode, errorBody));
        }

        return response;
    }

    private static async Task<string> SafeReadContentAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            return await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// Extracts human-readable errors from a Maxio error payload. Maxio has been observed to
    /// return {"errors":[...]}, {"errors":"..."}, and {"error":"..."} shapes.
    /// </summary>
    private static IReadOnlyList<string> ExtractErrors(HttpStatusCode statusCode, string body)
    {
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var document = JsonDocument.Parse(body);
                if (document.RootElement.ValueKind == JsonValueKind.Object)
                {
                    if (TryReadStrings(document.RootElement, "errors") is { Count: > 0 } errors)
                    {
                        return errors;
                    }
                    if (TryReadStrings(document.RootElement, "error") is { Count: > 0 } single)
                    {
                        return single;
                    }
                }
            }
            catch (JsonException)
            {
                // Fall through to the raw-body fallback below.
            }
        }

        var fallback = string.IsNullOrWhiteSpace(body) ? $"HTTP {(int)statusCode}" : Truncate(body);
        return new[] { fallback };
    }

    private static List<string>? TryReadStrings(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var property))
        {
            return null;
        }

        var errors = new List<string>();
        switch (property.ValueKind)
        {
            case JsonValueKind.String:
                errors.Add(property.GetString()!);
                break;
            case JsonValueKind.Array:
                foreach (var item in property.EnumerateArray())
                {
                    errors.Add(item.ValueKind == JsonValueKind.String ? item.GetString()! : item.ToString());
                }
                break;
        }
        return errors.Count > 0 ? errors : null;
    }

    private static string Truncate(string value, int maxLength = 500) =>
        value.Length <= maxLength ? value : value.Substring(0, maxLength) + "...";

    private static IReadOnlyList<T> Unwrap<T, TEnvelope>(IReadOnlyList<TEnvelope> envelopes, Func<TEnvelope, T?> selector)
        where TEnvelope : class
    {
        var results = new List<T>();
        foreach (var envelope in envelopes)
        {
            var item = selector(envelope);
            if (item is not null)
            {
                results.Add(item);
            }
        }
        return results;
    }

    private static async Task<T> DeserializeAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var deserialized = await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions, cancellationToken);
        return deserialized ?? throw new MaxioApiException((int)response.StatusCode, new[] { "Maxio returned an empty or unparseable response body." });
    }

    private string ResolveBaseAddress()
    {
        var settings = _settings.Value;

        if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            // Optional override: used verbatim as the API base address. The trailing slash is
            // required so relative API paths combine correctly (Uri semantics).
            return settings.BaseUrl.TrimEnd('/') + "/";
        }

        if (string.IsNullOrWhiteSpace(settings.Subdomain))
        {
            throw new InvalidOperationException(
                "Maxio integration is not configured: set Maxio:BaseUrl, or Maxio:Subdomain " +
                "(via user-secrets in Development, or Maxio__Subdomain environment variables).");
        }

        return $"https://{settings.Subdomain}.chargify.com";
    }

    private string RequireApiKey()
    {
        var apiKey = _settings.Value.ApiKey;
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException(
                "Maxio integration is not configured: set Maxio:ApiKey " +
                "(via user-secrets in Development, or Maxio__ApiKey environment variables).");
        }
        return apiKey;
    }
}
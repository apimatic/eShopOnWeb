using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// HTTP client for the Maxio Advanced Billing REST API.
/// </summary>
/// <remarks>
/// <para>
/// Contract verified against the official Maxio developer portal (developers.maxio.com) and the Maxio sandbox:
/// </para>
/// <list type="bullet">
/// <item><description>Base URL: https://{subdomain}.chargify.com (US) or the configured Maxio:BaseUrl override.</description></item>
/// <item><description>Authentication: HTTP Basic — the site API key as username and "X" as password.</description></item>
/// <item><description>GET /product_families/handle:{handle}/products.json — paginated (page, per_page &lt;= 200).</description></item>
/// <item><description>GET /products/handle/{handle}.json — 404 with an empty body when unknown.</description></item>
/// <item><description>GET /customers/lookup.json?reference={reference} — 404 with an empty body when unknown.</description></item>
/// <item><description>POST /customers.json — 201; a duplicate reference returns 422 {"errors": [...]}.</description></item>
/// <item><description>GET /customers/{id}/subscriptions.json — not paginated.</description></item>
/// <item><description>POST /subscriptions.json — 201; supports a top-level uniqueness_token for duplicate prevention (409 on replay).</description></item>
/// </list>
/// </remarks>
public class MaxioBillingClient : IMaxioBillingClient
{
    private const int MaxPageSize = 200;
    private const int MaxPages = 25; // safety bound for the paged products loop (5,000 products)

    private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioBillingClient> _logger;

    public MaxioBillingClient(HttpClient httpClient, IOptions<MaxioOptions> options, ILogger<MaxioBillingClient> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(string productFamilyHandle, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(productFamilyHandle))
        {
            throw new ArgumentException("A product family handle is required.", nameof(productFamilyHandle));
        }

        var products = new List<MaxioProduct>();
        for (var page = 1; page <= MaxPages; page++)
        {
            // The path parameter accepts the family id or its handle prefixed with "handle:",
            // which keeps this stable across Maxio re-seeds (numeric ids are reassigned).
            var path = $"product_families/handle:{Uri.EscapeDataString(productFamilyHandle)}/products.json?page={page}&per_page={MaxPageSize}";
            var batch = await GetAsync<ProductListResponse>(path, cancellationToken);
            if (batch is null)
            {
                if (page == 1)
                {
                    // Make a misconfigured Maxio:ProductFamilyHandle explicit instead of returning an empty catalog.
                    throw new MaxioApiException(
                        (int)HttpStatusCode.NotFound,
                        new[] { $"Product family '{productFamilyHandle}' was not found in this Maxio site." });
                }

                break;
            }

            products.AddRange(batch.Where(item => item.Product is not null).Select(item => item.Product!));
            if (batch.Count < MaxPageSize)
            {
                break;
            }
        }

        return products;
    }

    public async Task<MaxioProduct?> GetProductByHandleAsync(string handle, CancellationToken cancellationToken = default)
    {
        var path = $"products/handle/{Uri.EscapeDataString(handle)}.json";
        var response = await GetAsync<ProductResponse>(path, cancellationToken);
        return response?.Product;
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var response = await GetAsync<CustomerResponse>(path, cancellationToken);
        return response?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(NewMaxioCustomer customer, CancellationToken cancellationToken = default)
    {
        var payload = new CustomerRequest { Customer = customer };
        var response = await PostAsync<CustomerResponse>("customers.json", payload, cancellationToken);
        if (response?.Customer is null)
        {
            throw new MaxioApiException((int)HttpStatusCode.BadGateway, new[] { "Maxio returned an empty customer response." });
        }

        return response.Customer;
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        var path = $"customers/{customerId}/subscriptions.json";
        var response = await GetAsync<SubscriptionListResponse>(path, cancellationToken);
        if (response is null)
        {
            return Array.Empty<MaxioSubscription>();
        }

        return response.Where(item => item.Subscription is not null).Select(item => item.Subscription!).ToList();
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(NewMaxioSubscription subscription, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(subscription.ProductHandle) && subscription.ProductId is null)
        {
            throw new ArgumentException("Either ProductHandle or ProductId must be specified.", nameof(subscription));
        }

        if (subscription.CustomerId is null && string.IsNullOrWhiteSpace(subscription.CustomerReference))
        {
            throw new ArgumentException("Either CustomerId or CustomerReference must be specified.", nameof(subscription));
        }

        var payload = new CreateSubscriptionRequest
        {
            Subscription = new SubscriptionPayload
            {
                ProductHandle = subscription.ProductHandle,
                ProductId = subscription.ProductId,
                CustomerId = subscription.CustomerId,
                CustomerReference = subscription.CustomerReference,
                PaymentCollectionMethod = subscription.PaymentCollectionMethod
            },
            // Top-level duplicate-prevention token: a retry with the same token is rejected (409)
            // instead of creating a second subscription. Tokens are retained for at least 60 minutes.
            UniquenessToken = subscription.UniquenessToken
        };

        var response = await PostAsync<SubscriptionResponse>("subscriptions.json", payload, cancellationToken);
        if (response?.Subscription is null)
        {
            throw new MaxioApiException((int)HttpStatusCode.BadGateway, new[] { "Maxio returned an empty subscription response." });
        }

        return response.Subscription;
    }

    private async Task<T?> GetAsync<T>(string path, CancellationToken cancellationToken)
        where T : class
    {
        using var request = BuildRequest(HttpMethod.Get, path);
        using var response = await SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            // Maxio answers 404 with an empty body for unknown lookups; callers treat that as "not found".
            return null;
        }

        await EnsureSuccessAsync(response, path);
        return await ReadAsync<T>(response, path);
    }

    private async Task<T?> PostAsync<T>(string path, object payload, CancellationToken cancellationToken)
        where T : class
    {
        using var request = BuildRequest(HttpMethod.Post, path);
        request.Content = new StringContent(
            JsonSerializer.Serialize(payload, payload.GetType(), JsonOptions),
            Encoding.UTF8,
            "application/json");
        using var response = await SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response, path);
        return await ReadAsync<T>(response, path);
    }

    private HttpRequestMessage BuildRequest(HttpMethod method, string path)
    {
        var baseUri = ResolveBaseUri();
        var request = new HttpRequestMessage(method, new Uri(baseUri, path));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        // Maxio API authentication: HTTP Basic with the site API key as the username.
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ApiKey}:X"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        return request;
    }

    private Uri ResolveBaseUri()
    {
        try
        {
            return _options.ResolveBaseUri();
        }
        catch (InvalidOperationException ex)
        {
            // Surface a missing configuration as a 503 from the endpoint rather than a startup failure,
            // so hosts that do not use the Maxio integration are unaffected.
            throw new MaxioApiException((int)HttpStatusCode.ServiceUnavailable, new[] { ex.Message }, ex.Message);
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _httpClient.SendAsync(request, cancellationToken);
            _logger.LogInformation("Maxio API {Method} {Path} responded {StatusCode}.",
                request.Method, request.RequestUri?.PathAndQuery, (int)response.StatusCode);
            return response;
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Maxio API request to {Path} failed.", request.RequestUri?.AbsolutePath);
            throw new MaxioApiException((int)HttpStatusCode.BadGateway, new[] { $"Could not reach the Maxio API: {ex.Message}" });
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Maxio API request to {Path} timed out.", request.RequestUri?.AbsolutePath);
            throw new MaxioApiException((int)HttpStatusCode.GatewayTimeout, new[] { "The Maxio API request timed out." });
        }
    }

    private async Task EnsureSuccessAsync(HttpResponseMessage response, string path)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var body = await response.Content.ReadAsStringAsync();
        var errors = ParseErrors(body);
        throw new MaxioApiException((int)response.StatusCode, errors,
            $"Maxio API request '{path}' failed with status {(int)response.StatusCode}: {string.Join(" ", errors)}");
    }

    private static async Task<T?> ReadAsync<T>(HttpResponseMessage response, string path)
        where T : class
    {
        var body = await response.Content.ReadAsStringAsync();
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(body, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new MaxioApiException((int)HttpStatusCode.BadGateway, new[] { $"Could not parse the Maxio API response: {ex.Message}" });
        }
    }

    /// <summary>
    /// Maxio error bodies are usually {"errors": ["msg", ...]} but can also be {"errors": {"field": ["msg"]}}.
    /// </summary>
    private static IReadOnlyList<string> ParseErrors(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return Array.Empty<string>();
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("errors", out var errors))
            {
                if (errors.ValueKind == JsonValueKind.Array)
                {
                    var messages = errors.EnumerateArray()
                        .Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() : e.ToString())
                        .Where(m => !string.IsNullOrWhiteSpace(m))
                        .Select(m => m!)
                        .ToList();
                    if (messages.Count > 0)
                    {
                        return messages;
                    }
                }

                if (errors.ValueKind == JsonValueKind.Object)
                {
                    var flattened = errors.EnumerateObject()
                        .SelectMany(property => property.Value.ValueKind == JsonValueKind.Array
                            ? property.Value.EnumerateArray().Select(v => v.ToString())
                            : new[] { property.Value.ToString() })
                        .ToList();
                    if (flattened.Count > 0)
                    {
                        return flattened;
                    }
                }
            }
        }
        catch (JsonException)
        {
            // fall through to the raw body
        }

        return new[] { body.Length > 500 ? body.Substring(0, 500) : body };
    }

    // --- Maxio response/request envelope types ---
    // Maxio wraps single resources in an object ({"customer": {...}}) and lists in arrays of wrapped objects.

    private class ProductResponse
    {
        public MaxioProduct? Product { get; set; }
    }

    // List endpoints return a top-level JSON array of wrapper objects; List<T>-derived types bind them directly.
    private class ProductListResponse : List<ProductWrapper>
    {
    }

    private class ProductWrapper
    {
        public MaxioProduct? Product { get; set; }
    }

    private class CustomerResponse
    {
        public MaxioCustomer? Customer { get; set; }
    }

    private class CustomerRequest
    {
        public NewMaxioCustomer? Customer { get; set; }
    }

    private class SubscriptionResponse
    {
        public MaxioSubscription? Subscription { get; set; }
    }

    private class SubscriptionListResponse : List<SubscriptionWrapper>
    {
    }

    private class SubscriptionWrapper
    {
        public MaxioSubscription? Subscription { get; set; }
    }

    private class CreateSubscriptionRequest
    {
        public SubscriptionPayload? Subscription { get; set; }
        public string? UniquenessToken { get; set; }
    }

    private class SubscriptionPayload
    {
        public string? ProductHandle { get; set; }
        public long? ProductId { get; set; }
        public long? CustomerId { get; set; }
        public string? CustomerReference { get; set; }
        public string? PaymentCollectionMethod { get; set; }
    }
}
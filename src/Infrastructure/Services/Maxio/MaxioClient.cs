using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Services.Maxio.Models;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Services.Maxio;

/// <summary>
/// Minimal HTTP client for the Maxio Advanced Billing API (the Chargify-compatible
/// REST API). Wire contract verified against the Maxio API and documented at
/// https://developers.maxio.com — see the integration README for details.
/// </summary>
public class MaxioClient
{
    // Maxio's documented Basic-auth convention: the API key is the username and
    // the password is the literal placeholder "x".
    private const string BasicAuthPasswordPlaceholder = "x";

    private const int DefaultPageSize = 100;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly MaxioOptions _options;
    private readonly IAppLogger<MaxioClient> _logger;

    public MaxioClient(HttpClient httpClient, IOptions<MaxioOptions> options, IAppLogger<MaxioClient> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;
    }

    /// <summary>
    /// GET /product_families.json — all product families on the site.
    /// </summary>
    public async Task<IReadOnlyList<MaxioProductFamily>> ListProductFamiliesAsync(CancellationToken cancellationToken = default)
    {
        var response = await SendAsync<List<MaxioProductFamilyEnvelope>>(HttpMethod.Get, "product_families.json", body: null, cancellationToken).ConfigureAwait(false);
        return response?.Select(envelope => envelope.ProductFamily).Where(family => family is not null).ToList() ?? new List<MaxioProductFamily>();
    }

    /// <summary>
    /// Finds a product family by its (stable) handle. The API has no
    /// by-handle lookup, so this filters the family list client-side.
    /// </summary>
    public async Task<MaxioProductFamily?> FindProductFamilyByHandleAsync(string handle, CancellationToken cancellationToken = default)
    {
        var families = await ListProductFamiliesAsync(cancellationToken).ConfigureAwait(false);
        return families.FirstOrDefault(family =>
            string.Equals(family.Handle, handle, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// GET /products.json?product_family_id={id} — the products (plans) in a family.
    /// </summary>
    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(int productFamilyId, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync<List<MaxioProductEnvelope>>(
            HttpMethod.Get,
            $"products.json?product_family_id={productFamilyId}",
            body: null,
            cancellationToken).ConfigureAwait(false);

        return response?.Select(envelope => envelope.Product).Where(product => product is not null).ToList() ?? new List<MaxioProduct>();
    }

    /// <summary>
    /// GET /products/{id}.json — a single product. Returns null when not found.
    /// </summary>
    public async Task<MaxioProduct?> GetProductAsync(int productId, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync<MaxioProductEnvelope>(HttpMethod.Get, $"products/{productId}.json", body: null, cancellationToken, returnNullOnNotFound: true).ConfigureAwait(false);
        return response?.Product;
    }

    /// <summary>
    /// GET /customers.json?reference={reference} — reads a customer by their
    /// unique reference. Returns null when no customer carries the reference.
    /// </summary>
    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync<MaxioCustomerEnvelope>(
            HttpMethod.Get,
            $"customers.json?reference={Uri.EscapeDataString(reference)}",
            body: null,
            cancellationToken,
            returnNullOnNotFound: true).ConfigureAwait(false);

        return response?.Customer;
    }

    /// <summary>
    /// POST /customers.json — creates a customer. References are unique per
    /// site; a duplicate reference fails with 422.
    /// </summary>
    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerRequest request, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync<MaxioCustomerEnvelope>(
            HttpMethod.Post,
            "customers.json",
            new MaxioCustomerRequestEnvelope(request),
            cancellationToken).ConfigureAwait(false);

        return response?.Customer ?? throw new MaxioApiException((int)HttpStatusCode.BadGateway, new[] { "Maxio returned an empty customer response." });
    }

    /// <summary>
    /// GET /subscriptions.json?customer_id={id} — a customer's subscriptions.
    /// </summary>
    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync<List<MaxioSubscriptionEnvelope>>(
            HttpMethod.Get,
            $"subscriptions.json?customer_id={customerId}&per_page={DefaultPageSize}",
            body: null,
            cancellationToken).ConfigureAwait(false);

        return response?.Select(envelope => envelope.Subscription).Where(subscription => subscription is not null).ToList() ?? new List<MaxioSubscription>();
    }

    /// <summary>
    /// GET /subscriptions/lookup.json?reference={reference} — finds a single
    /// subscription by its reference. Returns null when none exists.
    /// </summary>
    public async Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync<MaxioSubscriptionEnvelope>(
            HttpMethod.Get,
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}",
            body: null,
            cancellationToken,
            returnNullOnNotFound: true).ConfigureAwait(false);

        return response?.Subscription;
    }

    /// <summary>
    /// POST /subscriptions.json — subscribes a customer to a product.
    /// </summary>
    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioSubscriptionRequest request, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync<MaxioSubscriptionEnvelope>(
            HttpMethod.Post,
            "subscriptions.json",
            new MaxioSubscriptionRequestEnvelope(request),
            cancellationToken).ConfigureAwait(false);

        return response?.Subscription ?? throw new MaxioApiException((int)HttpStatusCode.BadGateway, new[] { "Maxio returned an empty subscription response." });
    }

    private async Task<TResponse?> SendAsync<TResponse>(
        HttpMethod method,
        string path,
        object? body,
        CancellationToken cancellationToken,
        bool returnNullOnNotFound = false)
    {
        var baseAddress = EnsureConfigured();

        using var request = new HttpRequestMessage(method, new Uri(baseAddress, path));
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ApiKey}:{BasicAuthPasswordPlaceholder}")));

        if (body is not null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body, body.GetType(), JsonOptions), Encoding.UTF8, "application/json");
        }

        _logger.LogInformation("Maxio API request: {Method} {Path}", method.Method, path);

        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);

        if (response.IsSuccessStatusCode)
        {
            var content = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(content))
            {
                return default;
            }

            return JsonSerializer.Deserialize<TResponse>(content, JsonOptions);
        }

        var errors = await ParseErrorMessagesAsync(response, cancellationToken).ConfigureAwait(false);

        if (returnNullOnNotFound && response.StatusCode == HttpStatusCode.NotFound)
        {
            _logger.LogInformation("Maxio API lookup returned 404 for {Method} {Path}", method.Method, path);
            return default;
        }

        _logger.LogWarning("Maxio API request failed: {Method} {Path} -> {StatusCode}: {Errors}", method.Method, path, (int)response.StatusCode, string.Join(" ", errors));

        throw new MaxioApiException((int)response.StatusCode, errors);
    }

    private Uri EnsureConfigured()
    {
        if (string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            throw new MaxioConfigurationException(
                $"The Maxio integration is not configured. Set '{MaxioOptions.ConfigurationSectionName}:ApiKey' (e.g. via .NET user-secrets or the MAXIO_API_KEY environment variable).");
        }

        var baseAddress = _options.ResolveBaseAddress();
        if (baseAddress is null)
        {
            throw new MaxioConfigurationException(
                $"The Maxio integration is not configured. Set '{MaxioOptions.ConfigurationSectionName}:Subdomain' or '{MaxioOptions.ConfigurationSectionName}:BaseUrl'.");
        }

        return baseAddress;
    }

    /// <summary>
    /// Maxio error bodies come as {"errors":["..."]}, {"errors":{"field":["..."]}}
    /// or {"errors":"..."}; parse them defensively and fall back to the raw body.
    /// </summary>
    private static async Task<IReadOnlyList<string>> ParseErrorMessagesAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        string content;
        try
        {
            content = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            content = string.Empty;
        }

        if (string.IsNullOrWhiteSpace(content))
        {
            return new[] { response.ReasonPhrase ?? "No error details returned by Maxio." };
        }

        try
        {
            using var document = JsonDocument.Parse(content);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("errors", out var errorsElement))
            {
                switch (errorsElement.ValueKind)
                {
                    case JsonValueKind.String:
                        return new[] { errorsElement.GetString()! };
                    case JsonValueKind.Array:
                        return errorsElement.EnumerateArray()
                            .Select(element => element.ToString())
                            .Where(message => !string.IsNullOrWhiteSpace(message))
                            .ToList();
                    case JsonValueKind.Object:
                        return errorsElement.EnumerateObject()
                            .SelectMany(property => property.Value.ValueKind == JsonValueKind.Array
                                ? property.Value.EnumerateArray().Select(element => $"{property.Name}: {element}")
                                : new[] { $"{property.Name}: {property.Value}" })
                            .Where(message => !string.IsNullOrWhiteSpace(message))
                            .ToList();
                }
            }
        }
        catch (JsonException)
        {
            // Fall through to the raw-body fallback below.
        }

        var truncated = content.Length > 500 ? content.Substring(0, 500) : content;
        return new[] { truncated };
    }
}
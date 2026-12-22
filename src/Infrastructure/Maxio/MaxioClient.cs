using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Maxio.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Hand-written client for the Maxio (Advanced Billing) REST API, built strictly against
/// the OpenAPI specification in <c>maxio-spec/maxio/openapi.yaml</c>:
/// <list type="bullet">
/// <item><description>Server template <c>https://{site}.chargify.com</c> (overridable via <c>Maxio:BaseUrl</c>).</description></item>
/// <item><description>Security scheme <c>BasicAuth</c>: HTTP Basic with the API key as username and <c>x</c> as password.</description></item>
/// <item><description>Operations: product families/products, customer create/lookup, subscription create/lookup/list.</description></item>
/// </list>
/// </summary>
public sealed class MaxioClient
{
    // Per the spec's BasicAuth security scheme: "The username is a Maxio Chargify API
    // key. The password is x."
    private const string BasicAuthPassword = "x";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly HttpClient _httpClient;
    private readonly ILogger<MaxioClient> _logger;
    private readonly MaxioOptions _options;

    public MaxioClient(HttpClient httpClient, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        _logger = logger;
        _options = options.Value;

        if (string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            throw new InvalidOperationException(
                $"Maxio integration is not configured: set '{MaxioOptions.SectionName}:ApiKey' " +
                "(e.g. via user-secrets or the MAXIO_API_KEY environment variable).");
        }

        _httpClient = httpClient;
        _httpClient.BaseAddress = _options.ResolveBaseAddress();

        var credentials = Convert.ToBase64String(
            Encoding.ASCII.GetBytes($"{_options.ApiKey}:{BasicAuthPassword}"));
        _httpClient.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", credentials);
        _httpClient.DefaultRequestHeaders.Accept.ParseAdd("application/json");
    }

    /// <summary>
    /// GET /product_families.json — List Product Families.
    /// </summary>
    public async Task<IReadOnlyList<MaxioProductFamily>> GetProductFamiliesAsync(CancellationToken cancellationToken = default)
    {
        var response = await GetAsync<List<MaxioProductFamilyResponse>>("product_families.json", cancellationToken);
        return response.Select(x => x.ProductFamily).Where(x => x is not null).Select(x => x!).ToList();
    }

    /// <summary>
    /// GET /product_families/{product_family_id}/products.json — List Products for Product Family.
    /// </summary>
    public async Task<IReadOnlyList<MaxioProduct>> GetFamilyProductsAsync(long productFamilyId, CancellationToken cancellationToken = default)
    {
        var response = await GetAsync<List<MaxioProductResponse>>(
            $"product_families/{productFamilyId}/products.json", cancellationToken);
        return response.Select(x => x.Product).Where(x => x is not null).Select(x => x!).ToList();
    }

    /// <summary>
    /// GET /customers/lookup.json — Read Customer by Reference. Returns <c>null</c> when
    /// no customer exists for the given reference (the API answers 404).
    /// </summary>
    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var response = await GetAsync<MaxioCustomerResponse?>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}",
            cancellationToken,
            notFoundIsNull: true);
        return response?.Customer;
    }

    /// <summary>
    /// POST /customers.json — Create Customer.
    /// </summary>
    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomerRequest request, CancellationToken cancellationToken = default)
    {
        var response = await PostAsync<MaxioCustomerResponse>("customers.json", request, cancellationToken);
        return response.Customer;
    }

    /// <summary>
    /// GET /subscriptions/lookup.json — Find Subscription by reference. Returns <c>null</c>
    /// when no subscription exists for the given reference (the API answers 404).
    /// </summary>
    public async Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var response = await GetAsync<MaxioSubscriptionResponse?>(
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}",
            cancellationToken,
            notFoundIsNull: true);
        return response?.Subscription;
    }

    /// <summary>
    /// POST /subscriptions.json — Create Subscription (201 Created).
    /// </summary>
    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscriptionRequest request, CancellationToken cancellationToken = default)
    {
        var response = await PostAsync<MaxioSubscriptionResponse>("subscriptions.json", request, cancellationToken);
        return response.Subscription;
    }

    /// <summary>
    /// GET /customers/{customer_id}/subscriptions.json — List Customer Subscriptions.
    /// </summary>
    public async Task<IReadOnlyList<MaxioSubscription>> GetCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        var response = await GetAsync<List<MaxioSubscriptionResponse>>(
            $"customers/{customerId}/subscriptions.json", cancellationToken);
        return response.Select(x => x.Subscription).Where(x => x is not null).Select(x => x!).ToList();
    }

    private async Task<T?> GetAsync<T>(string relativeUrl, CancellationToken cancellationToken, bool notFoundIsNull = false)
    {
        using var response = await _httpClient.GetAsync(relativeUrl, cancellationToken);

        if (notFoundIsNull && response.StatusCode == HttpStatusCode.NotFound)
        {
            return default;
        }

        await EnsureSuccessAsync(response, cancellationToken);
        var payload = await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken);
        return payload;
    }

    private async Task<T> PostAsync<T>(string relativeUrl, object request, CancellationToken cancellationToken)
    {
        using var response = await _httpClient.PostAsJsonAsync(relativeUrl, request, JsonOptions, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        var payload = await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken);
        return payload ?? throw new MaxioApiException(response.StatusCode, "Maxio API returned an empty response body.", null);
    }

    private async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        string? body = null;
        try
        {
            body = await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not read error body from {Url}", response.RequestMessage?.RequestUri);
        }

        var message = ExtractErrorMessage(body)
            ?? $"Maxio API request failed with status {(int)response.StatusCode} ({response.ReasonPhrase}).";

        _logger.LogWarning("Maxio API error {StatusCode} from {Url}: {Message}",
            (int)response.StatusCode, response.RequestMessage?.RequestUri, message);

        throw new MaxioApiException(response.StatusCode, message, body);
    }

    /// <summary>
    /// Best-effort extraction of the error message from the Maxio error payloads
    /// ({"errors": [...]} as a list of strings, a list of objects, or a string map).
    /// </summary>
    private static string? ExtractErrorMessage(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return Truncate(body);
            }

            if (!document.RootElement.TryGetProperty("errors", out var errors))
            {
                return Truncate(body);
            }

            var messages = new List<string>();
            switch (errors.ValueKind)
            {
                case JsonValueKind.String:
                    messages.Add(errors.GetString()!);
                    break;
                case JsonValueKind.Array:
                    foreach (var item in errors.EnumerateArray())
                    {
                        switch (item.ValueKind)
                        {
                            case JsonValueKind.String:
                                messages.Add(item.GetString()!);
                                break;
                            case JsonValueKind.Object:
                                foreach (var property in item.EnumerateObject())
                                {
                                    messages.Add($"{property.Name}: {property.Value}");
                                }
                                break;
                            default:
                                messages.Add(item.ToString());
                                break;
                        }
                    }
                    break;
                case JsonValueKind.Object:
                    foreach (var property in errors.EnumerateObject())
                    {
                        messages.Add($"{property.Name}: {property.Value}");
                    }
                    break;
            }

            return messages.Count > 0 ? string.Join(" ", messages.Distinct()) : Truncate(body);
        }
        catch (JsonException)
        {
            return Truncate(body);
        }
    }

    private static string Truncate(string value) =>
        value.Length <= 500 ? value : value.Substring(0, 500) + "...";
}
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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Thin HTTP client for the Maxio Advanced Billing API.
///
/// Endpoint contract (verified against the live Maxio API and the official
/// developers.maxio.com reference):
///   Base URL   https://{subdomain}.chargify.com (or Maxio:BaseUrl override)
///   Auth       HTTP Basic, username = API key, password = "x"
///   Customers  GET  /customers/lookup.json?reference={ref}   (200 customer / 404 when absent)
///              POST /customers.json                          (201, {"customer": {...}})
///   Catalog    GET  /product_families.json                   ([{"product_family": {...}}, ...])
///              GET  /product_families/{id}/products.json     ([{"product": {...}}, ...], paginated)
///   Subs       GET  /customers/{id}/subscriptions.json       ([{"subscription": {...}}, ...])
///              POST /subscriptions.json                      (201, {"subscription": {...}})
///
/// Responses may or may not wrap the payload in a single-key envelope
/// ({"customer": ...} / [{"product": ...}]); both shapes are handled.
/// </summary>
public class MaxioClient
{
    private const int PageSize = 100;
    private const int MaxPages = 100;

    private readonly HttpClient _http;
    private readonly ILogger<MaxioClient> _logger;
    private readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web);

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        _logger = logger;
        var opts = options.Value;
        opts.Validate();

        _http = http;
        _http.BaseAddress = opts.ResolveBaseUrl();
        // Maxio Advanced Billing uses HTTP Basic auth: API key as username, "x" as password.
        var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{opts.ApiKey}:x"));
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("eShopOnWeb-PublicApi/1.0");
    }

    /// <summary>
    /// Looks up a customer by their <c>reference</c> value.
    /// Returns null when no customer with that reference exists (Maxio answers 404).
    /// </summary>
    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var url = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        try
        {
            using var response = await SendAsync(() => _http.GetAsync(url, cancellationToken), $"lookup customer by reference '{reference}'");
            return await ReadSingleAsync<MaxioCustomer>(response, "customer", cancellationToken);
        }
        catch (MaxioApiException ex) when (ex.IsNotFound)
        {
            // Maxio answers 404 when no customer carries the given reference — that is a
            // valid "customer does not exist yet" outcome, not an error.
            return null;
        }
    }

    /// <summary>Creates a customer. Maxio answers 201 with the created customer.</summary>
    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerRequest request, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(
            () => _http.PostAsync("customers.json", new StringContent(JsonSerializer.Serialize(request, _jsonOptions), Encoding.UTF8, "application/json"), cancellationToken),
            "create customer");

        return await ReadSingleAsync<MaxioCustomer>(response, "customer", cancellationToken)
               ?? throw new MaxioApiException(response.StatusCode, "Customer creation returned no customer payload.", null);
    }

    /// <summary>Lists all (non-archived and archived) product families on the site.</summary>
    public async Task<IReadOnlyList<MaxioProductFamily>> ListProductFamiliesAsync(CancellationToken cancellationToken = default)
    {
        var families = new Dictionary<long, MaxioProductFamily>();
        for (var page = 1; page <= MaxPages; page++)
        {
            using var response = await SendAsync(() => _http.GetAsync($"product_families.json?per_page={PageSize}&page={page}", cancellationToken), $"list product families (page {page})");
            var batch = await ReadListAsync<MaxioProductFamily>(response, "product_family", cancellationToken);

            var added = 0;
            foreach (var family in batch)
            {
                if (families.TryAdd(family.Id, family))
                {
                    added++;
                }
            }

            // Stops on a short page, and also guards endpoints that ignore pagination
            // parameters by stopping when a page contributes nothing new.
            if (batch.Count < PageSize || added == 0)
            {
                break;
            }
        }

        return families.Values.ToList();
    }

    /// <summary>Lists the products (plans) belonging to a product family.</summary>
    public async Task<IReadOnlyList<MaxioProduct>> ListProductsForProductFamilyAsync(long productFamilyId, CancellationToken cancellationToken = default)
    {
        var products = new Dictionary<long, MaxioProduct>();
        for (var page = 1; page <= MaxPages; page++)
        {
            using var response = await SendAsync(() => _http.GetAsync($"product_families/{productFamilyId}/products.json?per_page={PageSize}&page={page}", cancellationToken), $"list products for product family {productFamilyId} (page {page})");
            var batch = await ReadListAsync<MaxioProduct>(response, "product", cancellationToken);

            var added = 0;
            foreach (var product in batch)
            {
                if (products.TryAdd(product.Id, product))
                {
                    added++;
                }
            }

            if (batch.Count < PageSize || added == 0)
            {
                break;
            }
        }

        return products.Values.ToList();
    }

    /// <summary>Lists all subscriptions belonging to a customer.</summary>
    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(
            () => _http.GetAsync($"customers/{customerId}/subscriptions.json?per_page={PageSize}", cancellationToken),
            $"list subscriptions for customer {customerId}");

        return (await ReadListAsync<MaxioSubscription>(response, "subscription", cancellationToken)).ToList();
    }

    /// <summary>
    /// Creates a subscription for a customer and product. Maxio answers 201 with the
    /// created subscription (state, next_assessment_at, product, ...).
    /// </summary>
    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioSubscriptionRequest request, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(
            () => _http.PostAsync("subscriptions.json", new StringContent(JsonSerializer.Serialize(request, _jsonOptions), Encoding.UTF8, "application/json"), cancellationToken),
            "create subscription");

        return await ReadSingleAsync<MaxioSubscription>(response, "subscription", cancellationToken)
               ?? throw new MaxioApiException(response.StatusCode, "Subscription creation returned no subscription payload.", null);
    }

    private async Task<HttpResponseMessage> SendAsync(Func<Task<HttpResponseMessage>> send, string operation)
    {
        try
        {
            var response = await send();
            if (response.IsSuccessStatusCode)
            {
                return response;
            }

            var (statusCode, errors, message) = await ReadErrorAsync(response);
            _logger.LogWarning("Maxio API {Operation} failed with {StatusCode}: {Detail}", operation, (int)statusCode, message ?? string.Join("; ", errors));
            response.Dispose();
            throw new MaxioApiException(statusCode, message, errors);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(ex, "Maxio API {Operation} could not reach the API.", operation);
            throw;
        }
    }

    private static async Task<(HttpStatusCode statusCode, List<string> errors, string? message)> ReadErrorAsync(HttpResponseMessage response)
    {
        List<string> errors = new();
        string? message = null;
        try
        {
            var body = await response.Content.ReadAsStringAsync();
            if (!string.IsNullOrWhiteSpace(body))
            {
                var payload = JsonSerializer.Deserialize<MaxioErrorPayload>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                errors = payload?.Errors ?? new List<string>();
                message = payload?.Message;
            }
        }
        catch (JsonException)
        {
            // Non-JSON error body (e.g. an HTML gateway page); surface the status only.
        }

        return (response.StatusCode, errors, message);
    }

    private async Task<T?> ReadSingleAsync<T>(HttpResponseMessage response, string wrapperKey, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

        var root = document.RootElement;
        if (root.ValueKind == JsonValueKind.Object)
        {
            if (root.TryGetProperty(wrapperKey, out var wrapped) && wrapped.ValueKind != JsonValueKind.Null)
            {
                return wrapped.Deserialize<T>(_jsonOptions);
            }

            return root.Deserialize<T>(_jsonOptions);
        }

        return default;
    }

    private async Task<List<T>> ReadListAsync<T>(HttpResponseMessage response, string wrapperKey, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

        var result = new List<T>();
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var element in root.EnumerateArray())
        {
            T? item;
            if (element.ValueKind == JsonValueKind.Object
                && element.TryGetProperty(wrapperKey, out var wrapped)
                && wrapped.ValueKind == JsonValueKind.Object)
            {
                item = wrapped.Deserialize<T>(_jsonOptions);
            }
            else
            {
                item = element.Deserialize<T>(_jsonOptions);
            }

            if (item is not null)
            {
                result.Add(item);
            }
        }

        return result;
    }
}
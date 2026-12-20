using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.PublicApi.Subscriptions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions.Maxio;

/// <summary>
/// HTTP client built directly against the Maxio Advanced Billing OpenAPI spec in
/// <c>maxio-spec/maxio/openapi.yaml</c>: Basic auth (API key / <c>x</c>), JSON bodies,
/// wrapped responses, <c>.json</c> paths and the spec's server URL template.
/// </summary>
public sealed class MaxioClient : IMaxioClient
{
    // The spec caps per_page at 200 for the list endpoints that support paging.
    private const int PageSize = 200;
    private const int MaxPages = 50;

    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _httpClient;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioClient> _logger;

    public MaxioClient(HttpClient httpClient, IOptions<MaxioSettings> settings, ILogger<MaxioClient> logger)
    {
        _settings = settings.Value;
        _httpClient = httpClient;
        _logger = logger;

        if (string.IsNullOrWhiteSpace(_settings.ApiKey))
        {
            throw new InvalidOperationException("Maxio:ApiKey must be configured before using the Maxio client.");
        }

        if (!string.IsNullOrWhiteSpace(_settings.BaseUrl))
        {
            // The override is used verbatim, per the configuration contract.
            _httpClient.BaseAddress = new Uri(_settings.BaseUrl, UriKind.Absolute);
        }
        else
        {
            if (string.IsNullOrWhiteSpace(_settings.Subdomain))
            {
                throw new InvalidOperationException("Maxio:Subdomain must be configured when Maxio:BaseUrl is not set.");
            }

            // Spec: x-server-configuration -> environments[US].servers[production] =
            // https://{site}.chargify.com
            _httpClient.BaseAddress = new Uri($"https://{_settings.Subdomain}.chargify.com", UriKind.Absolute);
        }

        _httpClient.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_settings.ApiKey}:x")));
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public async Task<IReadOnlyList<MaxioProductFamily>> ListProductFamiliesAsync(CancellationToken cancellationToken)
    {
        // GET /product_families.json — the spec defines no paging parameters for this operation.
        var families = await SendAsync<List<MaxioProductFamilyResponse>>(
            HttpMethod.Get, "product_families.json", null, cancellationToken);

        return (families ?? new List<MaxioProductFamilyResponse>())
            .Select(response => response.ProductFamily)
            .Where(family => family is not null)
            .Select(family => family!)
            .ToList();
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(CancellationToken cancellationToken)
    {
        var products = new List<MaxioProduct>();

        // GET /products.json supports page and per_page (maximum 200).
        for (var page = 1; page <= MaxPages; page++)
        {
            var query = new Dictionary<string, string>
            {
                ["page"] = page.ToString(CultureInfo.InvariantCulture),
                ["per_page"] = PageSize.ToString(CultureInfo.InvariantCulture)
            };

            var batch = await SendAsync<List<MaxioProductResponse>>(
                HttpMethod.Get, "products.json", null, cancellationToken, query) ?? new List<MaxioProductResponse>();

            products.AddRange(batch
                .Select(response => response.Product)
                .Where(product => product is not null)
                .Select(product => product!));

            if (batch.Count < PageSize)
            {
                break;
            }
        }

        return products;
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var query = new Dictionary<string, string> { ["reference"] = reference };
        try
        {
            var response = await SendAsync<MaxioCustomerResponse>(
                HttpMethod.Get, "customers/lookup.json", null, cancellationToken, query);
            return response?.Customer;
        }
        catch (MaxioApiException ex) when (ex.StatusCode == (int)HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomerRequest request, CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioCustomerResponse>(
            HttpMethod.Post, "customers.json", request, cancellationToken);

        return response?.Customer
            ?? throw new MaxioApiException(502, new[] { "Maxio customer response did not contain a customer." }, "customers.json");
    }

    public async Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var query = new Dictionary<string, string> { ["reference"] = reference };
        try
        {
            var response = await SendAsync<MaxioSubscriptionResponse>(
                HttpMethod.Get, "subscriptions/lookup.json", null, cancellationToken, query);
            return response?.Subscription;
        }
        catch (MaxioApiException ex) when (ex.StatusCode == (int)HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscriptionRequest request, CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioSubscriptionResponse>(
            HttpMethod.Post, "subscriptions.json", request, cancellationToken);

        return response?.Subscription
            ?? throw new MaxioApiException(502, new[] { "Maxio subscription response did not contain a subscription." }, "subscriptions.json");
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken)
    {
        var path = $"customers/{customerId.ToString(CultureInfo.InvariantCulture)}/subscriptions.json";
        var subscriptions = await SendAsync<List<MaxioSubscriptionResponse>>(HttpMethod.Get, path, null, cancellationToken);

        return (subscriptions ?? new List<MaxioSubscriptionResponse>())
            .Select(response => response.Subscription)
            .Where(subscription => subscription is not null)
            .Select(subscription => subscription!)
            .ToList();
    }

    private async Task<T?> SendAsync<T>(
        HttpMethod method,
        string path,
        object? payload,
        CancellationToken cancellationToken,
        IDictionary<string, string>? query = null) where T : class
    {
        var requestUri = query is null ? path : QueryHelpers.AddQueryString(path, query);

        using var request = new HttpRequestMessage(method, requestUri);
        if (payload is not null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(payload, SerializerOptions), Encoding.UTF8, "application/json");
        }

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);

        if (response.IsSuccessStatusCode)
        {
            return string.IsNullOrWhiteSpace(body) ? null : JsonSerializer.Deserialize<T>(body, SerializerOptions);
        }

        var errors = ExtractErrors(body);
        _logger.LogWarning("Maxio {Method} {Path} returned {StatusCode}: {Errors}",
            method, requestUri, (int)response.StatusCode, string.Join("; ", errors));

        throw new MaxioApiException((int)response.StatusCode, errors, requestUri);
    }

    private static IReadOnlyList<string> ExtractErrors(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return Array.Empty<string>();
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.TryGetProperty("errors", out var errors))
            {
                if (errors.ValueKind == JsonValueKind.Array)
                {
                    return errors.EnumerateArray()
                        .Select(error => error.ValueKind == JsonValueKind.String ? error.GetString() ?? string.Empty : error.ToString())
                        .Where(message => !string.IsNullOrWhiteSpace(message))
                        .ToList();
                }

                if (errors.ValueKind == JsonValueKind.Object)
                {
                    return errors.EnumerateObject()
                        .Select(property => $"{property.Name}: {property.Value}")
                        .ToList();
                }
            }
        }
        catch (JsonException)
        {
            // Fall through to the raw (truncated) body so no diagnostic information is lost.
        }

        return new[] { body.Length <= 500 ? body : body[..500] };
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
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

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

/// <summary>
/// HTTP implementation of the Maxio Billing API boundary.
/// Authentication is HTTP Basic with the API key as username and "X" as password,
/// as documented in the maxio-docs Billing API authentication guide.
/// </summary>
public sealed class MaxioApiClient : IMaxioApiClient
{
    private const int MaxPageSize = 200;
    private const int MaxPages = 20;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly string _basicAuthValue;
    private readonly string _familyHandle;
    private readonly ILogger<MaxioApiClient> _logger;

    public MaxioApiClient(HttpClient httpClient, IOptions<MaxioSettings> settings, ILogger<MaxioApiClient> logger)
    {
        if (string.IsNullOrWhiteSpace(settings.Value.ApiKey))
        {
            throw new InvalidOperationException(
                $"{MaxioSettings.SectionName}:ApiKey is required for subscription billing.");
        }

        if (string.IsNullOrWhiteSpace(settings.Value.ProductFamilyHandle))
        {
            throw new InvalidOperationException(
                $"{MaxioSettings.SectionName}:ProductFamilyHandle is required for subscription billing.");
        }

        _httpClient = httpClient;
        _basicAuthValue = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{settings.Value.ApiKey}:X"));
        _familyHandle = settings.Value.ProductFamilyHandle;
        _logger = logger;
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(CancellationToken cancellationToken)
    {
        var familyHandle = Uri.EscapeDataString(_familyHandle);
        var products = new List<MaxioProduct>();

        for (var page = 1; page <= MaxPages; page++)
        {
            // The product family may be addressed by id or by handle prefixed with "handle:".
            var path = $"product_families/handle%3A{familyHandle}/products.json?page={page}&per_page={MaxPageSize}";
            var items = await GetListAsync<ProductEnvelope, MaxioProduct>(path, item => item.Product, cancellationToken);

            products.AddRange(items);
            if (items.Count < MaxPageSize)
            {
                break;
            }
        }

        return products;
    }

    public async Task<MaxioSite?> GetSiteAsync(CancellationToken cancellationToken)
    {
        var response = await GetAsync<SiteResponse>("site.json", cancellationToken);
        return response?.Site;
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var response = await GetAsync<CustomerResponse>(path, cancellationToken, allowNotFound: true);
        return response?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(CreateCustomerRequest request, CancellationToken cancellationToken)
    {
        var response = await PostAsync<CustomerResponse, CreateCustomerRequest>("customers.json", request, cancellationToken);
        return response.Customer ?? throw new InvalidOperationException("Maxio did not return a customer after creation.");
    }

    public async Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var response = await GetAsync<SubscriptionResponse>(path, cancellationToken, allowNotFound: true);
        return response?.Subscription;
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(CreateSubscriptionRequest request, CancellationToken cancellationToken)
    {
        var response = await PostAsync<SubscriptionResponse, CreateSubscriptionRequest>("subscriptions.json", request, cancellationToken);
        return response.Subscription ?? throw new InvalidOperationException("Maxio did not return a subscription after creation.");
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken)
    {
        var subscriptions = new List<MaxioSubscription>();

        for (var page = 1; page <= MaxPages; page++)
        {
            var path = $"customers/{customerId}/subscriptions.json?page={page}&per_page={MaxPageSize}";
            var items = await GetListAsync<SubscriptionEnvelope, MaxioSubscription>(path, item => item.Subscription, cancellationToken);

            subscriptions.AddRange(items);
            if (items.Count < MaxPageSize)
            {
                break;
            }
        }

        return subscriptions;
    }

    private async Task<IReadOnlyList<TValue>> GetListAsync<TEnvelope, TValue>(
        string path,
        Func<TEnvelope, TValue?> selector,
        CancellationToken cancellationToken)
        where TValue : class
    {
        var body = await GetBodyAsync(path, cancellationToken);
        if (string.IsNullOrWhiteSpace(body))
        {
            return Array.Empty<TValue>();
        }

        // The documented schema shows an "items" array; live responses may be a bare array.
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body);
        }
        catch (JsonException ex)
        {
            throw new MaxioApiException(HttpStatusCode.OK, "GET", path, Array.Empty<string>(),
                $"Maxio GET {path} returned invalid JSON: {ex.Message}");
        }

        using (document)
        {
            var root = document.RootElement;
            var items = root.ValueKind switch
            {
                JsonValueKind.Array => root,
                JsonValueKind.Object when root.TryGetProperty("items", out var envelopeItems) => envelopeItems,
                _ => throw new MaxioApiException(HttpStatusCode.OK, "GET", path, Array.Empty<string>(),
                    $"Maxio GET {path} returned an unexpected list shape.")
            };

            var values = new List<TValue>();
            foreach (var element in items.EnumerateArray())
            {
                var envelope = element.Deserialize<TEnvelope>(JsonOptions);
                var value = envelope is null ? null : selector(envelope);
                if (value is not null)
                {
                    values.Add(value);
                }
            }

            return values;
        }
    }

    private async Task<T?> GetAsync<T>(string path, CancellationToken cancellationToken, bool allowNotFound = false)
        where T : class
    {
        var body = await GetBodyAsync(path, cancellationToken, allowNotFound);
        return Deserialize<T>(body, path, "GET");
    }

    private async Task<T> PostAsync<T, TBody>(string path, TBody body, CancellationToken cancellationToken)
        where T : class
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = JsonContent.Create(body, options: JsonOptions)
        };
        var responseBody = await SendAsync(request, path, cancellationToken, allowNotFound: false);
        return Deserialize<T>(responseBody, path, "POST")
            ?? throw new InvalidOperationException($"Maxio returned an empty response for POST {path}.");
    }

    private async Task<string?> GetBodyAsync(string path, CancellationToken cancellationToken, bool allowNotFound = false)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        return await SendAsync(request, path, cancellationToken, allowNotFound);
    }

    private async Task<string?> SendAsync(
        HttpRequestMessage request,
        string path,
        CancellationToken cancellationToken,
        bool allowNotFound)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", _basicAuthValue);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var response = await _httpClient.SendAsync(request, cancellationToken);

        if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var errors = ExtractErrors(body);
            _logger.LogWarning("Maxio {Method} {Path} failed with {StatusCode}: {Errors}",
                request.Method, path, (int)response.StatusCode, string.Join("; ", errors));
            throw new MaxioApiException(
                response.StatusCode,
                request.Method.Method,
                path,
                errors,
                $"Maxio {request.Method} {path} failed with HTTP {(int)response.StatusCode}.");
        }

        return body;
    }

    private static T? Deserialize<T>(string? body, string path, string method)
        where T : class
    {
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
            throw new MaxioApiException(
                HttpStatusCode.OK,
                method,
                path,
                Array.Empty<string>(),
                $"Maxio {method} {path} returned invalid JSON: {ex.Message}");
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
            using var document = JsonDocument.Parse(body);
            if (!document.RootElement.TryGetProperty("errors", out var errors))
            {
                return Array.Empty<string>();
            }

            var result = new List<string>();
            if (errors.ValueKind == JsonValueKind.Array)
            {
                result.AddRange(errors.EnumerateArray()
                    .Take(5)
                    .Select(item => item.ValueKind == JsonValueKind.String
                        ? item.GetString() ?? string.Empty
                        : item.ToString()));
            }
            else if (errors.ValueKind == JsonValueKind.Object)
            {
                result.AddRange(errors.EnumerateObject()
                    .Take(5)
                    .Select(property => $"{property.Name}: {property.Value}"));
            }
            else if (errors.ValueKind == JsonValueKind.String)
            {
                result.Add(errors.GetString() ?? string.Empty);
            }

            return result
                .Where(error => !string.IsNullOrWhiteSpace(error))
                .Select(error => error.Length > 300 ? error[..300] : error)
                .ToList();
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }
}

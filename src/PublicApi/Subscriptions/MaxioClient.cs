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
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioClient : IMaxioClient
{
    private const int MaxPageSize = 200;
    private const int MaxPages = 50;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioClient> _logger;
    private readonly IMemoryCache _memoryCache;

    public MaxioClient(
        HttpClient httpClient,
        IOptions<MaxioSettings> settings,
        ILogger<MaxioClient> logger,
        IMemoryCache memoryCache)
    {
        _httpClient = httpClient;
        _settings = settings.Value;
        _logger = logger;
        _memoryCache = memoryCache;
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListFamilyProductsAsync(CancellationToken cancellationToken = default)
    {
        var familyHandle = _settings.ProductFamilyHandle?.Trim();
        if (string.IsNullOrWhiteSpace(familyHandle))
        {
            throw new MaxioConfigurationException("Maxio:ProductFamilyHandle must be configured.");
        }

        var products = new List<MaxioProduct>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var path = $"product_families/handle:{Uri.EscapeDataString(familyHandle)}/products.json";
            var query = $"per_page={MaxPageSize}&page={page}";
            using var response = await SendAsync(HttpMethod.Get, path, query, null, retry: true, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw await CreateApiExceptionAsync(response, cancellationToken);
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            var items = Deserialize<List<MaxioProductEnvelope>>(body) ?? new List<MaxioProductEnvelope>();
            if (items.Count == 0)
            {
                break;
            }

            foreach (var item in items)
            {
                if (item.Product is not null)
                {
                    products.Add(item.Product);
                }
            }

            if (items.Count < MaxPageSize)
            {
                break;
            }
        }

        return products;
    }

    public async Task<MaxioCustomer?> LookupCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var path = "customers/lookup.json";
        var query = $"reference={Uri.EscapeDataString(reference)}";
        using var response = await SendAsync(HttpMethod.Get, path, query, null, retry: true, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw await CreateApiExceptionAsync(response, cancellationToken);
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        return Deserialize<MaxioCustomerEnvelope>(body)?.Customer;
    }

    public async Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken = default)
    {
        var cacheKey = $"maxio:site:{_settings.ResolveBaseUrl()}";
        if (_memoryCache.TryGetValue(cacheKey, out MaxioSite? cached) && cached is not null)
        {
            return cached;
        }

        using var response = await SendAsync(HttpMethod.Get, "site.json", null, null, retry: true, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw await CreateApiExceptionAsync(response, cancellationToken);
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        var site = Deserialize<MaxioSiteEnvelope>(body)?.Site
            ?? throw new MaxioApiException(response.StatusCode, Array.Empty<string>(), "Maxio Billing API returned an empty site response.", body);
        _memoryCache.Set(cacheKey, site, TimeSpan.FromMinutes(5));
        return site;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerAttributes attributes, string uniquenessToken, CancellationToken cancellationToken = default)
    {
        var requestBody = new MaxioCreateCustomerRequest
        {
            Customer = attributes,
            UniquenessToken = uniquenessToken
        };

        using var response = await SendAsync(HttpMethod.Post, "customers.json", null, requestBody, retry: true, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw await CreateApiExceptionAsync(response, cancellationToken);
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        var customer = Deserialize<MaxioCustomerEnvelope>(body)?.Customer;
        return customer ?? throw new MaxioApiException(response.StatusCode, Array.Empty<string>(), "Maxio Billing API returned an empty customer response.", body);
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken = default)
    {
        var path = $"customers/{customerId}/subscriptions.json";
        using var response = await SendAsync(HttpMethod.Get, path, null, null, retry: true, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw await CreateApiExceptionAsync(response, cancellationToken);
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        var items = Deserialize<List<MaxioSubscriptionEnvelope>>(body) ?? new List<MaxioSubscriptionEnvelope>();
        return items.Where(i => i.Subscription is not null).Select(i => i.Subscription!).ToList();
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioSubscriptionAttributes attributes, string uniquenessToken, CancellationToken cancellationToken = default)
    {
        var requestBody = new MaxioCreateSubscriptionRequest
        {
            Subscription = attributes,
            UniquenessToken = uniquenessToken
        };

        using var response = await SendAsync(HttpMethod.Post, "subscriptions.json", null, requestBody, retry: true, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw await CreateApiExceptionAsync(response, cancellationToken);
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        var subscription = Deserialize<MaxioSubscriptionEnvelope>(body)?.Subscription;
        return subscription ?? throw new MaxioApiException(response.StatusCode, Array.Empty<string>(), "Maxio Billing API returned an empty subscription response.", body);
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string relativePath,
        string? query,
        object? body,
        bool retry,
        CancellationToken cancellationToken)
    {
        var apiKey = _settings.ApiKey?.Trim();
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new MaxioConfigurationException("Maxio:ApiKey must be configured.");
        }

        var url = BuildUrl(relativePath, query);
        var jsonBody = body is null ? null : JsonSerializer.Serialize(body, JsonOptions);
        var maxAttempts = retry ? 3 : 1;

        for (var attempt = 1; ; attempt++)
        {
            using var request = new HttpRequestMessage(method, url);
            request.Headers.Authorization = new AuthenticationHeaderValue(
                "Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes($"{apiKey}:X")));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (jsonBody is not null)
            {
                request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
            }

            HttpResponseMessage response;
            try
            {
                response = await _httpClient.SendAsync(request, cancellationToken);
            }
            catch (Exception ex) when (attempt < maxAttempts && !cancellationToken.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException)
            {
                _logger.LogWarning(ex, "Transient error calling Maxio Billing API {Method} {Path}; retrying attempt {Attempt}.", method, relativePath, attempt + 1);
                await DelayBeforeRetryAsync(attempt, cancellationToken);
                continue;
            }

            if (attempt < maxAttempts && ShouldRetry(response.StatusCode))
            {
                _logger.LogWarning("Maxio Billing API returned {StatusCode} for {Method} {Path}; retrying attempt {Attempt}.", (int)response.StatusCode, method, relativePath, attempt + 1);
                response.Dispose();
                await DelayBeforeRetryAsync(attempt, cancellationToken);
                continue;
            }

            return response;
        }
    }

    private Uri BuildUrl(string relativePath, string? query)
    {
        var baseUrl = _settings.ResolveBaseUrl();
        var path = relativePath.TrimStart('/');
        var url = $"{baseUrl}/{path}";
        if (!string.IsNullOrWhiteSpace(query))
        {
            url = $"{url}?{query}";
        }

        return new Uri(url, UriKind.Absolute);
    }

    private static bool ShouldRetry(HttpStatusCode statusCode)
    {
        return statusCode == (HttpStatusCode)429
            || statusCode == HttpStatusCode.RequestTimeout
            || (int)statusCode >= 500;
    }

    private static Task DelayBeforeRetryAsync(int attempt, CancellationToken cancellationToken)
    {
        return Task.Delay(TimeSpan.FromMilliseconds(250 * attempt * attempt), cancellationToken);
    }

    private static T? Deserialize<T>(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return default;
        }

        return JsonSerializer.Deserialize<T>(body, JsonOptions);
    }

    private static async Task<MaxioApiException> CreateApiExceptionAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        var errors = ParseErrors(body);
        var message = errors.Count > 0
            ? string.Join("; ", errors)
            : $"Maxio Billing API returned {(int)response.StatusCode} ({response.ReasonPhrase}).";
        return new MaxioApiException(response.StatusCode, errors, message, body);
    }

    private static IReadOnlyList<string> ParseErrors(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return Array.Empty<string>();
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("errors", out var errors))
                {
                    return ExtractErrors(errors);
                }

                if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String)
                {
                    return new[] { error.GetString() ?? string.Empty };
                }
            }
        }
        catch (JsonException)
        {
        }

        return Array.Empty<string>();
    }

    private static IReadOnlyList<string> ExtractErrors(JsonElement errors)
    {
        var results = new List<string>();
        switch (errors.ValueKind)
        {
            case JsonValueKind.Array:
                foreach (var item in errors.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        var value = item.GetString();
                        if (!string.IsNullOrWhiteSpace(value))
                        {
                            results.Add(value);
                        }
                    }
                    else if (item.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var property in item.EnumerateObject())
                        {
                            if (property.Value.ValueKind == JsonValueKind.String)
                            {
                                var value = property.Value.GetString();
                                if (!string.IsNullOrWhiteSpace(value))
                                {
                                    results.Add($"{property.Name}: {value}");
                                }
                            }
                            else
                            {
                                results.Add(property.Value.GetRawText());
                            }
                        }
                    }
                    else
                    {
                        results.Add(item.GetRawText());
                    }
                }
                break;
            case JsonValueKind.Object:
                foreach (var property in errors.EnumerateObject())
                {
                    if (property.Value.ValueKind == JsonValueKind.String)
                    {
                        var value = property.Value.GetString();
                        if (!string.IsNullOrWhiteSpace(value))
                        {
                            results.Add($"{property.Name}: {value}");
                        }
                    }
                    else
                    {
                        results.Add(property.Value.GetRawText());
                    }
                }
                break;
            case JsonValueKind.String:
                var single = errors.GetString();
                if (!string.IsNullOrWhiteSpace(single))
                {
                    results.Add(single);
                }
                break;
        }

        return results;
    }
}

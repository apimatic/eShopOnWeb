using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public interface IMaxioApiClient
{
    Task<IReadOnlyList<MaxioProduct>> GetProductsByFamilyHandleAsync(string familyHandle, CancellationToken cancellationToken = default);
    Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken = default);
    Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default);
    Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomerRequest request, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<MaxioSubscription>> GetCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken = default);
    Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscriptionRequest request, CancellationToken cancellationToken = default);
    Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default);
}

/// <summary>
/// Thin, strongly-typed Advanced Billing client. Authentication is HTTP Basic with the
/// API key as the user name and "x" as the password, as documented by Maxio.
/// </summary>
public sealed class MaxioApiClient : IMaxioApiClient
{
    private const int PageSize = 100;
    private static readonly TimeSpan FamilyCacheDuration = TimeSpan.FromHours(1);
    private static readonly TimeSpan SiteCacheDuration = TimeSpan.FromHours(24);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioApiClient> _logger;

    public MaxioApiClient(HttpClient httpClient, IMemoryCache cache, ILogger<MaxioApiClient> logger)
    {
        _httpClient = httpClient;
        _cache = cache;
        _logger = logger;
    }

    public async Task<IReadOnlyList<MaxioProduct>> GetProductsByFamilyHandleAsync(string familyHandle, CancellationToken cancellationToken = default)
    {
        var family = await FindProductFamilyAsync(familyHandle, cancellationToken);
        if (family is null)
        {
            throw new MaxioApiException(HttpStatusCode.NotFound, $"Maxio product family '{familyHandle}' was not found.");
        }

        try
        {
            return await GetProductsForFamilyAsync(family.Id, cancellationToken);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // Handles are stable but numeric ids can be reassigned when a site is
            // re-seeded. Drop the cached id, resolve again, and retry once.
            _cache.Remove(FamilyCacheKey(familyHandle));
            var refreshed = await FindProductFamilyAsync(familyHandle, cancellationToken);
            if (refreshed is null || refreshed.Id == family.Id)
            {
                throw;
            }

            return await GetProductsForFamilyAsync(refreshed.Id, cancellationToken);
        }
    }

    public async Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken = default)
    {
        if (_cache.TryGetValue(SiteCacheKey, out MaxioSite? cached) && cached is not null)
        {
            return cached;
        }

        var envelope = await GetAsync<MaxioSiteEnvelope>("site.json", cancellationToken);
        var site = envelope?.Site ?? throw new MaxioApiException(HttpStatusCode.BadGateway, "Maxio returned an empty site response.");
        _cache.Set(SiteCacheKey, site, SiteCacheDuration);
        return site;
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var envelope = await GetAsync<MaxioCustomerEnvelope>(path, cancellationToken, allowNotFound: true);
        return envelope?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomerRequest request, CancellationToken cancellationToken = default)
    {
        var envelope = await SendAsync<MaxioCustomerEnvelope>(
            HttpMethod.Post,
            "customers.json",
            new MaxioCreateCustomerEnvelope { Customer = request },
            cancellationToken);

        return envelope?.Customer ?? throw new MaxioApiException(HttpStatusCode.BadGateway, "Maxio returned an empty customer response.");
    }

    public async Task<IReadOnlyList<MaxioSubscription>> GetCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken = default)
    {
        var envelopes = await GetAsync<List<MaxioSubscriptionEnvelope>>($"customers/{customerId}/subscriptions.json", cancellationToken)
                        ?? new List<MaxioSubscriptionEnvelope>();

        return envelopes
            .Select(e => e.Subscription)
            .Where(s => s is not null)
            .Select(s => s!)
            .ToList();
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscriptionRequest request, CancellationToken cancellationToken = default)
    {
        var envelope = await SendAsync<MaxioSubscriptionEnvelope>(
            HttpMethod.Post,
            "subscriptions.json",
            new MaxioCreateSubscriptionEnvelope { Subscription = request },
            cancellationToken);

        return envelope?.Subscription ?? throw new MaxioApiException(HttpStatusCode.BadGateway, "Maxio returned an empty subscription response.");
    }

    public async Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var path = $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var envelope = await GetAsync<MaxioSubscriptionEnvelope>(path, cancellationToken, allowNotFound: true);
        return envelope?.Subscription;
    }

    private static string SiteCacheKey => "maxio:site";

    private static string FamilyCacheKey(string handle) => $"maxio:product-family:{handle.ToLowerInvariant()}";

    private async Task<MaxioProductFamily?> FindProductFamilyAsync(string familyHandle, CancellationToken cancellationToken)
    {
        var cacheKey = FamilyCacheKey(familyHandle);
        if (_cache.TryGetValue(cacheKey, out MaxioProductFamily? cached) && cached is not null)
        {
            return cached;
        }

        var envelopes = await GetAsync<List<MaxioProductFamilyEnvelope>>("product_families.json", cancellationToken)
                        ?? new List<MaxioProductFamilyEnvelope>();

        var family = envelopes
            .Select(e => e.ProductFamily)
            .FirstOrDefault(f => f is not null && string.Equals(f.Handle, familyHandle, StringComparison.OrdinalIgnoreCase));

        if (family is not null)
        {
            _cache.Set(cacheKey, family, FamilyCacheDuration);
        }

        return family;
    }

    private async Task<IReadOnlyList<MaxioProduct>> GetProductsForFamilyAsync(int familyId, CancellationToken cancellationToken)
    {
        var products = new List<MaxioProduct>();
        var page = 1;

        while (true)
        {
            var path = $"product_families/{familyId}/products.json?page={page}&per_page={PageSize}&include_archived=false";
            var envelopes = await GetAsync<List<MaxioProductEnvelope>>(path, cancellationToken)
                            ?? new List<MaxioProductEnvelope>();

            products.AddRange(envelopes
                .Select(e => e.Product)
                .Where(p => p is not null)
                .Select(p => p!));

            if (envelopes.Count < PageSize)
            {
                break;
            }

            page++;
        }

        return products.Where(p => p.ArchivedAt is null).ToList();
    }

    private Task<T?> GetAsync<T>(string path, CancellationToken cancellationToken, bool allowNotFound = false) =>
        SendAsync<T>(HttpMethod.Get, path, body: null, cancellationToken, allowNotFound);

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken cancellationToken, bool allowNotFound = false)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            var json = JsonSerializer.Serialize(body, JsonOptions);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        var logPath = path.Split('?')[0];
        _logger.LogDebug("Sending Maxio request {Method} {Path}", method.Method, logPath);

        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        var content = await response.Content.ReadAsStringAsync(cancellationToken);

        if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
        {
            return default;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw CreateApiException(response, content);
        }

        if (string.IsNullOrWhiteSpace(content))
        {
            return default;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(content, JsonOptions);
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Could not deserialize Maxio response for {Method} {Path}", method.Method, logPath);
            throw new MaxioApiException(HttpStatusCode.BadGateway, "Maxio returned a response that could not be read.", innerException: ex);
        }
    }

    private MaxioApiException CreateApiException(HttpResponseMessage response, string content)
    {
        var errors = new List<string>();

        if (!string.IsNullOrWhiteSpace(content))
        {
            try
            {
                var envelope = JsonSerializer.Deserialize<MaxioErrorEnvelope>(content, JsonOptions);
                if (envelope?.Errors is { Count: > 0 })
                {
                    errors.AddRange(envelope.Errors);
                }
            }
            catch (JsonException)
            {
                // Non-JSON error body; the status code is still useful.
            }
        }

        var logPath = response.RequestMessage?.RequestUri?.AbsolutePath ?? "unknown";
        _logger.LogWarning("Maxio request {Path} failed with status {StatusCode}", logPath, (int)response.StatusCode);

        var message = errors.Count > 0
            ? $"Maxio request failed with status {(int)response.StatusCode}: {string.Join("; ", errors)}"
            : $"Maxio request failed with status {(int)response.StatusCode} ({response.ReasonPhrase}).";

        return new MaxioApiException(response.StatusCode, message, errors);
    }
}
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

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Thin, server-side client for the Maxio Billing API. All credentials stay on this side of the wire.
/// It caps concurrency, backs off on 429s, and always sends a uniqueness token on money-moving writes.
/// </summary>
public sealed class MaxioApiClient
{
    private const int MaxConcurrentRequests = 4;
    private const int MaxRateLimitRetries = 3;
    private static readonly SemaphoreSlim RequestSlots = new(MaxConcurrentRequests);

    private readonly HttpClient _httpClient;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioApiClient> _logger;
    private readonly JsonSerializerOptions _jsonOptions;

    public MaxioApiClient(HttpClient httpClient, IOptions<MaxioSettings> options, ILogger<MaxioApiClient> logger)
    {
        _settings = options.Value;
        _logger = logger;

        if (string.IsNullOrWhiteSpace(_settings.ApiKey))
        {
            throw new BillingValidationException("Maxio:ApiKey is not configured.");
        }

        if (string.IsNullOrWhiteSpace(_settings.ProductFamilyHandle))
        {
            throw new BillingValidationException("Maxio:ProductFamilyHandle is not configured.");
        }

        _httpClient = httpClient;
        _httpClient.BaseAddress = new Uri(_settings.ResolveBaseUrl());
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_settings.ApiKey}:X")));
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("eShopOnWeb-Maxio-Subscription/1.0");

        _jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            DictionaryKeyPolicy = null,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };
    }

    public async Task<MaxioSite> GetSiteAsync(CancellationToken ct)
    {
        using var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, "site.json"), ct);
        await EnsureSuccessAsync(response, ct);
        return (await ReadAsync<MaxioSiteEnvelope>(response, ct))?.Site ?? new MaxioSite();
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListFamilyProductsAsync(string familyHandle, CancellationToken ct)
    {
        var path = $"product_families/handle:{Uri.EscapeDataString(familyHandle)}/products.json?per_page=200";
        using var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, path), ct);
        await EnsureSuccessAsync(response, ct);

        var envelopes = await ReadListAsync<MaxioProductEnvelope>(response, ct);
        return envelopes.Where(e => e.Product is not null).Select(e => e.Product!).ToList();
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken ct)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        using var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, path), ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, ct);
        return (await ReadAsync<MaxioCustomerEnvelope>(response, ct))?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(CreateCustomerPayload payload, string uniquenessToken, CancellationToken ct)
    {
        using var response = await PostAsync("customers.json", "customer", payload, uniquenessToken, ct);
        await EnsureSuccessAsync(response, ct);
        return (await ReadAsync<MaxioCustomerEnvelope>(response, ct))?.Customer
            ?? throw new BillingException("Maxio did not return the created customer.");
    }

    public async Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken ct)
    {
        var path = $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";
        using var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, path), ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, ct);
        return (await ReadAsync<MaxioSubscriptionEnvelope>(response, ct))?.Subscription;
    }

    public async Task<MaxioSubscription?> FindSubscriptionByIdAsync(long subscriptionId, CancellationToken ct)
    {
        using var response = await SendAsync(
            () => new HttpRequestMessage(HttpMethod.Get, $"subscriptions/{subscriptionId}.json"), ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, ct);
        return (await ReadAsync<MaxioSubscriptionEnvelope>(response, ct))?.Subscription;
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(CreateSubscriptionPayload payload, string uniquenessToken, CancellationToken ct)
    {
        using var response = await PostAsync("subscriptions.json", "subscription", payload, uniquenessToken, ct);
        await EnsureSuccessAsync(response, ct);
        return (await ReadAsync<MaxioSubscriptionEnvelope>(response, ct))?.Subscription
            ?? throw new BillingException("Maxio did not return the created subscription.");
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken ct)
    {
        var result = new List<MaxioSubscription>();
        const int perPage = 200;

        for (var page = 1; ; page++)
        {
            var path = $"customers/{customerId}/subscriptions.json?page={page}&per_page={perPage}";
            using var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, path), ct);
            await EnsureSuccessAsync(response, ct);

            var pageItems = await ReadListAsync<MaxioSubscriptionEnvelope>(response, ct);
            result.AddRange(pageItems.Where(e => e.Subscription is not null).Select(e => e.Subscription!));

            if (pageItems.Count < perPage)
            {
                break;
            }
        }

        return result;
    }

    private Task<HttpResponseMessage> PostAsync(
        string path, string rootKey, object payload, string uniquenessToken, CancellationToken ct)
    {
        // Maxio expects the uniqueness token as a sibling of the resource root key.
        var body = new Dictionary<string, object?>
        {
            [rootKey] = payload,
            ["uniqueness_token"] = uniquenessToken
        };

        return SendAsync(() => new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(JsonSerializer.Serialize(body, _jsonOptions), Encoding.UTF8, "application/json")
        }, ct);
    }

    private async Task<HttpResponseMessage> SendAsync(Func<HttpRequestMessage> requestFactory, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            HttpResponseMessage response;
            await RequestSlots.WaitAsync(ct);
            try
            {
                using var request = requestFactory();
                response = await _httpClient.SendAsync(request, ct);
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                // A Maxio call timed out. The caller must reconcile by reading the resource back.
                throw new BillingTimeoutException(
                    "The Maxio Billing API request timed out. The operation may have completed; check the subscription list before retrying.");
            }
            finally
            {
                RequestSlots.Release();
            }

            if ((int)response.StatusCode != 429 || attempt > MaxRateLimitRetries)
            {
                return response;
            }

            // Back off without holding a concurrency slot.
            var wait = GetRetryAfter(response) ?? TimeSpan.FromSeconds(Math.Pow(2, attempt));
            _logger.LogWarning("Maxio rate limited the request (attempt {Attempt}); backing off for {Delay}.", attempt, wait);
            response.Dispose();
            await Task.Delay(wait, ct);
        }
    }

    private static TimeSpan? GetRetryAfter(HttpResponseMessage response)
    {
        var value = response.Headers.RetryAfter?.Delta;
        if (value.HasValue)
        {
            return value;
        }

        if (response.Headers.RetryAfter?.Date is { } date)
        {
            var delay = date - DateTimeOffset.UtcNow;
            if (delay > TimeSpan.Zero)
            {
                return delay;
            }
        }

        return null;
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var body = await response.Content.ReadAsStringAsync(ct);
        throw MaxioApiException.From(response.StatusCode, body);
    }

    private async Task<T?> ReadAsync<T>(HttpResponseMessage response, CancellationToken ct)
    {
        var json = await response.Content.ReadAsStringAsync(ct);
        if (string.IsNullOrWhiteSpace(json))
        {
            return default;
        }

        return JsonSerializer.Deserialize<T>(json, _jsonOptions);
    }

    private async Task<IReadOnlyList<T>> ReadListAsync<T>(HttpResponseMessage response, CancellationToken ct)
    {
        var json = await response.Content.ReadAsStringAsync(ct);
        if (string.IsNullOrWhiteSpace(json))
        {
            return Array.Empty<T>();
        }

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        // Maxio returns bare arrays for these list endpoints; some sites wrap items in an object.
        var items = root.ValueKind == JsonValueKind.Array
            ? root
            : root.ValueKind == JsonValueKind.Object && root.TryGetProperty("items", out var wrapped)
                ? wrapped
                : default;

        if (items.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<T>();
        }

        return items.Deserialize<List<T>>(_jsonOptions) ?? new List<T>();
    }
}

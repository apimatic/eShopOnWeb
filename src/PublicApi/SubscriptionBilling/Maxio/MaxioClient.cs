using System;
using System.Collections.Generic;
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

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling.Maxio;

internal sealed class MaxioClient : IMaxioClient
{
    private const int PageSize = 100;
    private const int MaxPages = 20;
    private const int MaxRetries = 2;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly ILogger<MaxioClient> _logger;

    public MaxioClient(HttpClient httpClient, IOptions<MaxioSettings> settings, ILogger<MaxioClient> logger)
    {
        _httpClient = httpClient;
        _logger = logger;

        // Maxio OpenAPI spec: HTTP Basic, username = API key, password = "x".
        // Owned by the client so every construction path applies the spec's auth scheme.
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes($"{settings.Value.ApiKey}:x")));
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsInFamilyAsync(string familyHandle, CancellationToken cancellationToken)
    {
        var products = new List<MaxioProduct>();

        for (var page = 1; page <= MaxPages; page++)
        {
            var path = $"product_families/handle:{Uri.EscapeDataString(familyHandle)}/products.json?page={page}&per_page={PageSize}";
            var batch = await GetJsonAsync<List<MaxioProductEnvelope>>(path, HttpStatusCode.OK, cancellationToken);

            foreach (var envelope in batch)
            {
                if (envelope.Product is not null)
                {
                    products.Add(envelope.Product);
                }
            }

            if (batch.Count < PageSize)
            {
                break;
            }
        }

        return products;
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var (status, body) = await SendAsync(HttpMethod.Get, path, null, cancellationToken);

        if (status == HttpStatusCode.NotFound)
        {
            return null;
        }

        EnsureStatus(status, HttpStatusCode.OK, path, body);
        return Deserialize<MaxioCustomerEnvelope>(body, path).Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomer customer, CancellationToken cancellationToken)
    {
        const string path = "customers.json";
        var payload = JsonSerializer.Serialize(new MaxioCreateCustomerRequest { Customer = customer }, JsonOptions);
        var (status, body) = await SendAsync(HttpMethod.Post, path, payload, cancellationToken);

        // The spec documents 200 for this operation; the sandbox answers with 201. Both
        // carry the same Customer-Response schema, so accept either status.
        if (status is not (HttpStatusCode.OK or HttpStatusCode.Created))
        {
            throw MaxioApiException.Create(status, path, body);
        }

        return Deserialize<MaxioCustomerEnvelope>(body, path).Customer
            ?? throw new InvalidOperationException($"Maxio {path} did not return a customer.");
    }

    public async Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var (status, body) = await SendAsync(HttpMethod.Get, path, null, cancellationToken);

        if (status == HttpStatusCode.NotFound)
        {
            return null;
        }

        EnsureStatus(status, HttpStatusCode.OK, path, body);
        return Deserialize<MaxioSubscriptionEnvelope>(body, path).Subscription;
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken)
    {
        var subscriptions = new List<MaxioSubscription>();

        for (var page = 1; page <= MaxPages; page++)
        {
            var path = $"customers/{customerId}/subscriptions.json?page={page}&per_page={PageSize}";
            var batch = await GetJsonAsync<List<MaxioSubscriptionEnvelope>>(path, HttpStatusCode.OK, cancellationToken);

            foreach (var envelope in batch)
            {
                if (envelope.Subscription is not null)
                {
                    subscriptions.Add(envelope.Subscription);
                }
            }

            if (batch.Count < PageSize)
            {
                break;
            }
        }

        return subscriptions;
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscription subscription, CancellationToken cancellationToken)
    {
        const string path = "subscriptions.json";
        var payload = JsonSerializer.Serialize(new MaxioCreateSubscriptionRequest { Subscription = subscription }, JsonOptions);
        var (status, body) = await SendAsync(HttpMethod.Post, path, payload, cancellationToken);

        EnsureStatus(status, HttpStatusCode.Created, path, body);
        return Deserialize<MaxioSubscriptionEnvelope>(body, path).Subscription
            ?? throw new InvalidOperationException($"Maxio {path} did not return a subscription.");
    }

    private async Task<T> GetJsonAsync<T>(string path, HttpStatusCode expected, CancellationToken cancellationToken)
    {
        var (status, body) = await SendAsync(HttpMethod.Get, path, null, cancellationToken);
        EnsureStatus(status, expected, path, body);
        return Deserialize<T>(body, path);
    }

    private async Task<(HttpStatusCode Status, string Body)> SendAsync(
        HttpMethod method, string path, string? jsonBody, CancellationToken cancellationToken)
    {
        // Only GETs are retried: POST /subscriptions must never be replayed blindly. Its
        // deterministic reference (set by the service layer) is the idempotency guard.
        for (var attempt = 0; attempt <= MaxRetries; attempt++)
        {
            using var request = new HttpRequestMessage(method, path);
            if (jsonBody is not null)
            {
                request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
            }

            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            var status = response.StatusCode;
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogDebug("Maxio {Method} {Path} returned {StatusCode}", method.Method, path, (int)status);

            if (attempt >= MaxRetries || method != HttpMethod.Get || !IsTransient(status))
            {
                return (status, body);
            }

            var delay = GetRetryDelay(response, attempt);
            _logger.LogWarning("Transient Maxio response {StatusCode} for {Path}; retrying in {DelayMs}ms",
                (int)status, path, delay.TotalMilliseconds);
            await Task.Delay(delay, cancellationToken);
        }

        throw new InvalidOperationException("Unreachable Maxio retry path.");
    }

    private static bool IsTransient(HttpStatusCode status) =>
        status == HttpStatusCode.TooManyRequests || (int)status >= 500;

    private static TimeSpan GetRetryDelay(HttpResponseMessage response, int attempt)
    {
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter?.Delta is { } delta)
        {
            return delta;
        }

        if (retryAfter?.Date is { } date)
        {
            var until = date - DateTimeOffset.UtcNow;
            if (until > TimeSpan.Zero)
            {
                return until < TimeSpan.FromSeconds(30) ? until : TimeSpan.FromSeconds(30);
            }
        }

        return TimeSpan.FromMilliseconds((200 * (1 << attempt)) + Random.Shared.Next(0, 100));
    }

    private static void EnsureStatus(HttpStatusCode actual, HttpStatusCode expected, string path, string body)
    {
        if (actual != expected)
        {
            throw MaxioApiException.Create(actual, path, body);
        }
    }

    private static T Deserialize<T>(string body, string path)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(body, JsonOptions)
                ?? throw new InvalidOperationException($"Maxio {path} returned an empty response.");
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException($"Maxio {path} returned malformed JSON.", exception);
        }
    }
}

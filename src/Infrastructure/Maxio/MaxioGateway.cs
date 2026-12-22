using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Maxio.Models;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// HTTP implementation of <see cref="IMaxioGateway"/> against the Maxio
/// Advanced Billing OpenAPI specification (/maxio-spec/maxio/openapi.yaml):
/// Basic-auth with the API key as username and "x" as password, JSON bodies,
/// paginated list endpoints, and the spec's error model
/// (<c>{ "errors": [...] }</c> or <c>{ "errors": { field: message } }</c>).
///
/// The base address and auth header are configured by the caller (PublicApi's
/// Program.cs) when the typed client is registered.
/// </summary>
public sealed class MaxioGateway : IMaxioGateway
{
    /// <summary>Spec maximum for per_page (components/parameters/per-page.yaml).</summary>
    private const int MaxPerPage = 200;

    /// <summary>Safety valve for pagination loops (10,000 records).</summary>
    private const int MaxPages = 50;

    private static readonly TimeSpan[] RetryDelays =
    {
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(4)
    };

    private static readonly TimeSpan MaxRetryAfter = TimeSpan.FromSeconds(30);

    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly ILogger<MaxioGateway> _logger;

    public MaxioGateway(HttpClient httpClient, ILogger<MaxioGateway> logger)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(CancellationToken cancellationToken = default)
    {
        var products = new List<MaxioProduct>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await GetListAsync<ProductEnvelope>($"/products.json?page={page}&per_page={MaxPerPage}", cancellationToken);
            products.AddRange(batch
                .Select(envelope => envelope.Product)
                .Where(product => product is not null)
                .Select(product => product!));
            if (batch.Count < MaxPerPage)
            {
                break;
            }
        }

        return products;
    }

    /// <inheritdoc />
    public async Task<MaxioCustomer?> GetCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(reference))
        {
            throw new ArgumentException("Customer reference must not be empty.", nameof(reference));
        }

        var envelope = await GetLookupAsync<CustomerEnvelope>(
            $"/customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);
        return envelope?.Customer;
    }

    /// <inheritdoc />
    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomer customer, CancellationToken cancellationToken = default)
    {
        if (customer is null)
        {
            throw new ArgumentNullException(nameof(customer));
        }

        var envelope = await PostAsync<CustomerEnvelope>("/customers.json", new { customer }, cancellationToken);
        return envelope.Customer ?? throw new MaxioApiException(
            200, Array.Empty<string>(), "Maxio returned an empty customer response.");
    }

    /// <inheritdoc />
    public async Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(reference))
        {
            throw new ArgumentException("Subscription reference must not be empty.", nameof(reference));
        }

        var envelope = await GetLookupAsync<SubscriptionEnvelope>(
            $"/subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);
        return envelope?.Subscription;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MaxioSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        var subscriptions = new List<MaxioSubscription>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await GetListAsync<SubscriptionEnvelope>(
                $"/subscriptions.json?customer_id={customerId}&page={page}&per_page={MaxPerPage}", cancellationToken);
            subscriptions.AddRange(batch
                .Select(envelope => envelope.Subscription)
                .Where(subscription => subscription is not null)
                .Select(subscription => subscription!));
            if (batch.Count < MaxPerPage)
            {
                break;
            }
        }

        return subscriptions;
    }

    /// <inheritdoc />
    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioSubscription subscription, CancellationToken cancellationToken = default)
    {
        if (subscription is null)
        {
            throw new ArgumentNullException(nameof(subscription));
        }

        var envelope = await PostAsync<SubscriptionEnvelope>("/subscriptions.json", new { subscription }, cancellationToken);
        return envelope.Subscription ?? throw new MaxioApiException(
            201, Array.Empty<string>(), "Maxio returned an empty subscription response.");
    }

    // --- HTTP plumbing -------------------------------------------------------

    /// <summary>
    /// GET a list endpoint. Non-success statuses (including 404) are errors —
    /// only the by-reference lookups treat 404 as "not found".
    /// </summary>
    private async Task<List<TEnvelope>> GetListAsync<TEnvelope>(string path, CancellationToken cancellationToken)
        where TEnvelope : class
    {
        var response = await SendWithRetryAsync(HttpMethod.Get, () => new HttpRequestMessage(HttpMethod.Get, path), cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await ReadBodyAsync<List<TEnvelope>>(response, cancellationToken) ?? new List<TEnvelope>();
    }

    /// <summary>GET a by-reference lookup endpoint; 404 means "no match" and returns null.</summary>
    private async Task<TEnvelope?> GetLookupAsync<TEnvelope>(string path, CancellationToken cancellationToken)
        where TEnvelope : class
    {
        var response = await SendWithRetryAsync(HttpMethod.Get, () => new HttpRequestMessage(HttpMethod.Get, path), cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            response.Dispose();
            return null;
        }

        await EnsureSuccessAsync(response, cancellationToken);
        return await ReadBodyAsync<TEnvelope>(response, cancellationToken);
    }

    private async Task<TEnvelope> PostAsync<TEnvelope>(string path, object body, CancellationToken cancellationToken)
        where TEnvelope : class
    {
        var json = JsonSerializer.Serialize(body, SerializerOptions);
        var response = await SendWithRetryAsync(
            HttpMethod.Post,
            () =>
            {
                var request = new HttpRequestMessage(HttpMethod.Post, path)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                };
                return request;
            },
            cancellationToken);

        await EnsureSuccessAsync(response, cancellationToken);
        return await ReadBodyAsync<TEnvelope>(response, cancellationToken)
               ?? throw new MaxioApiException((int)response.StatusCode, Array.Empty<string>(), "Maxio returned an empty response body.");
    }

    /// <summary>
    /// Sends the request, retrying transient failures:
    /// - 429 on any method (the request was rate-limited and not processed, so a retry is safe),
    ///   honoring Retry-After when present;
    /// - 5xx on GET only (idempotent — a POST may already have been applied server-side).
    /// </summary>
    private async Task<HttpResponseMessage> SendWithRetryAsync(
        HttpMethod method, Func<HttpRequestMessage> requestFactory, CancellationToken cancellationToken)
    {
        var attempt = 0;
        while (true)
        {
            var response = await _httpClient.SendAsync(requestFactory(), cancellationToken);
            if (!ShouldRetry(method, response, attempt))
            {
                return response;
            }

            var delay = GetRetryDelay(response, attempt);
            _logger.LogWarning(
                "Maxio API responded {StatusCode}; retrying in {DelaySeconds}s (attempt {Attempt} of {MaxAttempts}).",
                (int)response.StatusCode, delay.TotalSeconds, attempt + 1, RetryDelays.Length + 1);
            response.Dispose();
            await Task.Delay(delay, cancellationToken);
            attempt++;
        }
    }

    private static bool ShouldRetry(HttpMethod method, HttpResponseMessage response, int attempt)
    {
        if (attempt >= RetryDelays.Length)
        {
            return false;
        }

        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            return true;
        }

        return method == HttpMethod.Get && (int)response.StatusCode >= 500;
    }

    private static TimeSpan GetRetryDelay(HttpResponseMessage response, int attempt)
    {
        if (response.StatusCode == HttpStatusCode.TooManyRequests &&
            response.Headers.RetryAfter?.Delta is TimeSpan delta &&
            delta > TimeSpan.Zero)
        {
            return delta <= MaxRetryAfter ? delta : MaxRetryAfter;
        }

        return RetryDelays[attempt];
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        var errors = MaxioErrorParser.Parse(body);
        var detail = errors.Count > 0 ? string.Join("; ", errors) : body;
        throw new MaxioApiException(
            (int)response.StatusCode,
            errors,
            $"Maxio API request failed with status {(int)response.StatusCode}: {detail}");
    }

    private static async Task<T?> ReadBodyAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
        where T : class
    {
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        return JsonSerializer.Deserialize<T>(body, SerializerOptions);
    }

    // --- Response envelopes (spec wraps every resource in a single-key object) ---

    private sealed class ProductEnvelope
    {
        [System.Text.Json.Serialization.JsonPropertyName("product")]
        public MaxioProduct? Product { get; set; }
    }

    private sealed class CustomerEnvelope
    {
        [System.Text.Json.Serialization.JsonPropertyName("customer")]
        public MaxioCustomer? Customer { get; set; }
    }

    private sealed class SubscriptionEnvelope
    {
        [System.Text.Json.Serialization.JsonPropertyName("subscription")]
        public MaxioSubscription? Subscription { get; set; }
    }
}

/// <summary>
/// Parses the Maxio error model from a response body. The spec allows
/// <c>{ "errors": ["msg", ...] }</c> (Error-List-Response) and
/// <c>{ "errors": { "field": "msg" } }</c> / <c>{ "errors": { "field": ["msg"] } }</c>
/// (Customer-Error-Response); anything else falls back to the raw body.
/// </summary>
internal static class MaxioErrorParser
{
    public static IReadOnlyList<string> Parse(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return Array.Empty<string>();
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("errors", out var errorsElement))
            {
                return new[] { body };
            }

            var messages = new List<string>();
            switch (errorsElement.ValueKind)
            {
                case JsonValueKind.Array:
                    foreach (var item in errorsElement.EnumerateArray())
                    {
                        messages.Add(item.ValueKind == JsonValueKind.String ? item.GetString()! : item.ToString());
                    }

                    break;
                case JsonValueKind.Object:
                    foreach (var property in errorsElement.EnumerateObject())
                    {
                        switch (property.Value.ValueKind)
                        {
                            case JsonValueKind.Array:
                                messages.AddRange(property.Value.EnumerateArray().Select(item =>
                                    item.ValueKind == JsonValueKind.String ? item.GetString()! : item.ToString()));
                                break;
                            case JsonValueKind.String:
                                messages.Add(property.Value.GetString()!);
                                break;
                            default:
                                messages.Add($"{property.Name}: {property.Value}");
                                break;
                        }
                    }

                    break;
                default:
                    messages.Add(errorsElement.ToString());
                    break;
            }

            return messages.Count > 0 ? messages : new[] { body };
        }
        catch (JsonException)
        {
            return new[] { body };
        }
    }
}
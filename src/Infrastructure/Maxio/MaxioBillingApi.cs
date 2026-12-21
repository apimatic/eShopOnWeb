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
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// HttpClient-based transport for the Maxio Billing API.
///
/// Authentication is HTTP Basic with the site API key as the username and "x"
/// as the password (set on the shared HttpClient by MaxioDependencies).
///
/// Resilience: transient failures (network errors, timeouts, HTTP 429 and 5xx)
/// are retried with exponential backoff, honouring Retry-After when present.
/// Maxio asks clients to slow down on 429 rather than hammer it, so retries
/// are capped and spaced out.
/// </summary>
public class MaxioBillingApi : IMaxioBillingApi
{
    private const int MaxAttempts = 3;
    private const int BaseRetryDelayMs = 1000;
    private const int MaxRetryAfterSeconds = 30;
    private const int MaxBodySnippetLength = 500;

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;

    public MaxioBillingApi(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var response = await SendWithRetryAsync(
            () => new HttpRequestMessage(HttpMethod.Get, $"/customers/lookup.json?reference={Uri.EscapeDataString(reference)}"),
            cancellationToken);

        try
        {
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            var envelope = await ReadEnvelopeAsync<MaxioCustomerResponse>(response, cancellationToken);
            return envelope?.Customer;
        }
        finally
        {
            response.Dispose();
        }
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerCreate customer, CancellationToken cancellationToken = default)
    {
        var body = new MaxioCreateCustomerRequest { Customer = customer };

        var response = await SendWithRetryAsync(
            () => new HttpRequestMessage(HttpMethod.Post, "/customers.json")
            {
                Content = CreateJsonContent(body)
            },
            cancellationToken);

        try
        {
            var envelope = await ReadEnvelopeAsync<MaxioCustomerResponse>(response, cancellationToken);
            return envelope?.Customer
                ?? throw new BillingApiException((int)response.StatusCode, "Maxio Billing API returned a customer response without a customer.");
        }
        finally
        {
            response.Dispose();
        }
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductFamilyProductsAsync(string productFamilyHandle, CancellationToken cancellationToken = default)
    {
        // Product families can be addressed by id or by "handle:{handle}".
        // Handles are stable across catalog re-seeds; numeric ids are not.
        var response = await SendWithRetryAsync(
            () => new HttpRequestMessage(HttpMethod.Get, $"/product_families/handle:{Uri.EscapeDataString(productFamilyHandle)}/products.json"),
            cancellationToken);

        try
        {
            var json = await ReadBodyAsync(response, cancellationToken);
            EnsureSuccessStatus(response, json);

            var items = JsonSerializer.Deserialize<List<MaxioProductResponse>>(json, ReadOptions)
                ?? new List<MaxioProductResponse>();

            return items
                .Where(item => item.Product != null)
                .Select(item => item.Product!)
                .ToList();
        }
        finally
        {
            response.Dispose();
        }
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioSubscriptionCreate subscription, string? uniquenessToken, CancellationToken cancellationToken = default)
    {
        var body = new MaxioCreateSubscriptionRequest
        {
            Subscription = subscription,
            UniquenessToken = uniquenessToken
        };

        var response = await SendWithRetryAsync(
            () => new HttpRequestMessage(HttpMethod.Post, "/subscriptions.json")
            {
                Content = CreateJsonContent(body)
            },
            cancellationToken);

        try
        {
            var envelope = await ReadEnvelopeAsync<MaxioSubscriptionResponse>(response, cancellationToken);
            return envelope?.Subscription
                ?? throw new BillingApiException((int)response.StatusCode, "Maxio Billing API returned a subscription response without a subscription.");
        }
        finally
        {
            response.Dispose();
        }
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        var response = await SendWithRetryAsync(
            () => new HttpRequestMessage(HttpMethod.Get, $"/customers/{customerId}/subscriptions.json"),
            cancellationToken);

        try
        {
            var json = await ReadBodyAsync(response, cancellationToken);
            EnsureSuccessStatus(response, json);

            return ParseSubscriptionList(json);
        }
        finally
        {
            response.Dispose();
        }
    }

    private static HttpContent CreateJsonContent<T>(T value)
    {
        var json = JsonSerializer.Serialize(value, WriteOptions);
        return new StringContent(json, Encoding.UTF8, "application/json");
    }

    private async Task<HttpResponseMessage> SendWithRetryAsync(Func<HttpRequestMessage> requestFactory, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            HttpResponseMessage response;
            try
            {
                response = await _httpClient.SendAsync(requestFactory(), cancellationToken);
            }
            catch (Exception ex) when (attempt < MaxAttempts && IsTransientException(ex, cancellationToken))
            {
                await DelayAsync(attempt, retryAfter: null, cancellationToken);
                continue;
            }

            if (attempt < MaxAttempts && IsTransientStatus(response.StatusCode))
            {
                var retryAfter = ReadRetryAfter(response);
                response.Dispose();
                await DelayAsync(attempt, retryAfter, cancellationToken);
                continue;
            }

            return response;
        }
    }

    private static bool IsTransientException(Exception exception, CancellationToken cancellationToken) =>
        // A cancelled caller token must not be retried; a client-side timeout has not.
        !cancellationToken.IsCancellationRequested &&
        (exception is HttpRequestException or TaskCanceledException);

    private static bool IsTransientStatus(HttpStatusCode statusCode) =>
        statusCode == (HttpStatusCode)429 || (int)statusCode >= 500;

    private static TimeSpan? ReadRetryAfter(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Retry-After", out var values))
        {
            return null;
        }

        var value = values.FirstOrDefault();
        if (value == null)
        {
            return null;
        }

        if (int.TryParse(value, out var seconds) && seconds > 0)
        {
            return TimeSpan.FromSeconds(Math.Min(seconds, MaxRetryAfterSeconds));
        }

        return null;
    }

    private static async Task DelayAsync(int attempt, TimeSpan? retryAfter, CancellationToken cancellationToken)
    {
        var delay = retryAfter ?? TimeSpan.FromMilliseconds(BaseRetryDelayMs * Math.Pow(2, attempt - 1));
        // Jitter avoids synchronized retries across instances.
        var jitter = TimeSpan.FromMilliseconds(Random.Shared.Next(0, 250));
        await Task.Delay(delay + jitter, cancellationToken);
    }

    private static async Task<string> ReadBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        EnsureSuccessStatus(response, json);
        return json;
    }

    private static async Task<T?> ReadEnvelopeAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
        where T : class
    {
        var json = await ReadBodyAsync(response, cancellationToken);
        return JsonSerializer.Deserialize<T>(json, ReadOptions);
    }

    private static void EnsureSuccessStatus(HttpResponseMessage response, string body)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var status = (int)response.StatusCode;
        var detail = ExtractErrorMessage(body);

        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            detail = "Maxio rejected the configured API credentials. Verify Maxio:ApiKey and Maxio:Subdomain.";
        }

        var snippet = detail.Length > MaxBodySnippetLength ? detail[..MaxBodySnippetLength] + "…" : detail;
        throw new BillingApiException(status, $"Maxio Billing API request failed with {status}: {snippet}");
    }

    private static string ExtractErrorMessage(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return "empty response body";
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<MaxioErrorListResponse>(body, ReadOptions);
            if (parsed?.Errors is { Count: > 0 })
            {
                return string.Join(" ", parsed.Errors);
            }
        }
        catch (JsonException)
        {
            // Fall through to the raw body.
        }

        return body;
    }

    /// <summary>
    /// Parses a subscription list response. The documented shape is an array of
    /// {"subscription": {...}} wrappers, but the parser also tolerates a bare
    /// array of subscriptions and a {"subscriptions": [...]} object so the
    /// integration does not break on envelope variations.
    /// </summary>
    private static IReadOnlyList<MaxioSubscription> ParseSubscriptionList(string json)
    {
        using var document = JsonDocument.Parse(json);
        var results = new List<MaxioSubscription>();

        void AddItem(JsonElement element)
        {
            var subscriptionElement = element;
            if (element.ValueKind == JsonValueKind.Object &&
                element.TryGetProperty("subscription", out var wrapped) &&
                wrapped.ValueKind == JsonValueKind.Object)
            {
                subscriptionElement = wrapped;
            }

            var subscription = subscriptionElement.Deserialize<MaxioSubscription>(ReadOptions);
            if (subscription != null)
            {
                results.Add(subscription);
            }
        }

        switch (document.RootElement.ValueKind)
        {
            case JsonValueKind.Array:
                foreach (var item in document.RootElement.EnumerateArray())
                {
                    AddItem(item);
                }

                break;

            case JsonValueKind.Object:
                if (document.RootElement.TryGetProperty("subscriptions", out var subscriptions) &&
                    subscriptions.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in subscriptions.EnumerateArray())
                    {
                        AddItem(item);
                    }
                }

                break;
        }

        return results;
    }
}
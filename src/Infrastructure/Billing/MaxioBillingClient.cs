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
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public interface IMaxioBillingClient
{
    Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<MaxioProduct>> GetProductsForFamilyAsync(string familyHandle, CancellationToken cancellationToken);
    Task<MaxioCustomer?> GetCustomerByReferenceAsync(string reference, CancellationToken cancellationToken);
    Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerAttributes attributes, string uniquenessToken, CancellationToken cancellationToken);
    Task<MaxioSubscription?> GetSubscriptionAsync(long subscriptionId, CancellationToken cancellationToken);
    Task<IReadOnlyList<MaxioSubscription>> GetCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken);
    Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscription subscription, string uniquenessToken, CancellationToken cancellationToken);
}

public class MaxioBillingClient : IMaxioBillingClient, IDisposable
{
    private const int MaxAttempts = 4;
    private const int MaxConcurrentRequests = 4;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly SemaphoreSlim _concurrency = new(MaxConcurrentRequests, MaxConcurrentRequests);
    private readonly SemaphoreSlim _siteLock = new(1, 1);
    private readonly ILogger<MaxioBillingClient> _logger;
    private MaxioSite? _cachedSite;

    public MaxioBillingClient(
        IOptions<MaxioSettings> options,
        IConfiguration configuration,
        ILogger<MaxioBillingClient> logger)
    {
        var settings = options.Value;
        settings.Validate();

        _logger = logger;
        var baseUrl = settings.ResolveBaseUrl(configuration["MAXIO_ENVIRONMENT"]);

        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AutomaticDecompression = DecompressionMethods.All
        };

        _httpClient = new HttpClient(handler)
        {
            BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/", UriKind.Absolute),
            Timeout = TimeSpan.FromSeconds(100)
        };

        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{settings.ApiKey}:X"));
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public async Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken)
    {
        if (_cachedSite is not null)
        {
            return _cachedSite;
        }

        await _siteLock.WaitAsync(cancellationToken);
        try
        {
            if (_cachedSite is not null)
            {
                return _cachedSite;
            }

            const string path = "site.json";
            var body = await SendAsync(HttpMethod.Get, path, null, false, cancellationToken);
            var site = Deserialize<MaxioSiteResponse>(body, path)?.Site;
            if (site is null)
            {
                throw new MaxioApiException(502, new[] { "Maxio returned an empty site response." });
            }

            _cachedSite = site;
            return site;
        }
        finally
        {
            _siteLock.Release();
        }
    }

    public async Task<IReadOnlyList<MaxioProduct>> GetProductsForFamilyAsync(string familyHandle, CancellationToken cancellationToken)
    {
        const int perPage = 200;
        const int maxPages = 50;
        var results = new List<MaxioProduct>();

        for (var page = 1; page <= maxPages; page++)
        {
            var path = $"product_families/handle:{Uri.EscapeDataString(familyHandle)}/products.json?page={page}&per_page={perPage}";
            var body = await SendAsync(HttpMethod.Get, path, null, false, cancellationToken);
            var items = Deserialize<MaxioProductList>(body, path) ?? new MaxioProductList();

            foreach (var item in items)
            {
                if (item.Product is not null)
                {
                    results.Add(item.Product);
                }
            }

            if (items.Count < perPage)
            {
                break;
            }
        }

        return results;
    }

    public async Task<MaxioCustomer?> GetCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var body = await SendAsync(HttpMethod.Get, path, null, true, cancellationToken);
        if (body is null)
        {
            return null;
        }

        return Deserialize<MaxioCustomerResponse>(body, path)?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(
        MaxioCustomerAttributes attributes,
        string uniquenessToken,
        CancellationToken cancellationToken)
    {
        const string path = "customers.json";
        var payload = new MaxioCreateCustomerRequest
        {
            Customer = attributes,
            UniquenessToken = uniquenessToken
        };

        var body = await SendAsync(HttpMethod.Post, path, payload, false, cancellationToken);
        var customer = Deserialize<MaxioCustomerResponse>(body, path)?.Customer;
        if (customer is null)
        {
            throw new MaxioApiException(502, new[] { "Maxio returned an empty customer response." });
        }

        return customer;
    }

    public async Task<MaxioSubscription?> GetSubscriptionAsync(long subscriptionId, CancellationToken cancellationToken)
    {
        var path = $"subscriptions/{subscriptionId}.json";
        var body = await SendAsync(HttpMethod.Get, path, null, true, cancellationToken);
        if (body is null)
        {
            return null;
        }

        return Deserialize<MaxioSubscriptionResponse>(body, path)?.Subscription;
    }

    public async Task<IReadOnlyList<MaxioSubscription>> GetCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        var path = $"customers/{customerId}/subscriptions.json";
        var body = await SendAsync(HttpMethod.Get, path, null, false, cancellationToken);
        var items = Deserialize<MaxioSubscriptionList>(body, path) ?? new MaxioSubscriptionList();
        var results = new List<MaxioSubscription>();

        foreach (var item in items)
        {
            if (item.Subscription is not null)
            {
                results.Add(item.Subscription);
            }
        }

        return results;
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(
        MaxioCreateSubscription subscription,
        string uniquenessToken,
        CancellationToken cancellationToken)
    {
        const string path = "subscriptions.json";
        var payload = new MaxioCreateSubscriptionRequest
        {
            Subscription = subscription,
            UniquenessToken = uniquenessToken
        };

        var body = await SendAsync(HttpMethod.Post, path, payload, false, cancellationToken);
        var created = Deserialize<MaxioSubscriptionResponse>(body, path)?.Subscription;
        if (created is null)
        {
            throw new MaxioApiException(502, new[] { "Maxio returned an empty subscription response." });
        }

        return created;
    }

    private async Task<string?> SendAsync(
        HttpMethod method,
        string relativePath,
        object? payload,
        bool allowNotFound,
        CancellationToken cancellationToken)
    {
        var jsonPayload = payload is null ? null : JsonSerializer.Serialize(payload, JsonOptions);
        Exception? lastException = null;

        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                using var request = new HttpRequestMessage(method, relativePath);
                if (jsonPayload is not null)
                {
                    request.Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json");
                }

                await _concurrency.WaitAsync(cancellationToken);
                try
                {
                    using var response = await _httpClient.SendAsync(
                        request,
                        HttpCompletionOption.ResponseHeadersRead,
                        cancellationToken);
                    var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
                    var statusCode = (int)response.StatusCode;

                    if (response.IsSuccessStatusCode)
                    {
                        return responseBody;
                    }

                    if (response.StatusCode == HttpStatusCode.NotFound && allowNotFound)
                    {
                        return null;
                    }

                    if (ShouldRetry(response.StatusCode) && attempt < MaxAttempts - 1)
                    {
                        var delay = GetRetryDelay(response, attempt);
                        _logger.LogWarning(
                            "Maxio API returned {StatusCode} for {Method} {Path}; retrying in {DelayMs}ms (attempt {Attempt}/{MaxAttempts}).",
                            statusCode,
                            method.Method,
                            relativePath,
                            (int)delay.TotalMilliseconds,
                            attempt + 1,
                            MaxAttempts);
                        await Task.Delay(delay, cancellationToken);
                        continue;
                    }

                    throw new MaxioApiException(statusCode, ParseErrors(responseBody, statusCode));
                }
                finally
                {
                    _concurrency.Release();
                }
            }
            catch (MaxioApiException)
            {
                throw;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                lastException = new MaxioApiException(
                    504,
                    new[] { "The Maxio API request timed out." });
            }
            catch (HttpRequestException ex)
            {
                lastException = new MaxioApiException(
                    502,
                    new[] { "Unable to reach the Maxio API." },
                    ex);
            }

            if (attempt < MaxAttempts - 1)
            {
                var delay = TimeSpan.FromMilliseconds(500 * (1 << attempt));
                _logger.LogWarning(
                    lastException,
                    "Maxio API request {Method} {Path} failed; retrying in {DelayMs}ms (attempt {Attempt}/{MaxAttempts}).",
                    method.Method,
                    relativePath,
                    (int)delay.TotalMilliseconds,
                    attempt + 1,
                    MaxAttempts);
                await Task.Delay(delay, cancellationToken);
                continue;
            }
        }

        if (lastException is MaxioApiException maxioException)
        {
            throw maxioException;
        }

        throw new MaxioApiException(502, new[] { "The Maxio API request failed." }, lastException);
    }

    private static bool ShouldRetry(HttpStatusCode statusCode)
    {
        var code = (int)statusCode;
        return statusCode == HttpStatusCode.TooManyRequests
            || statusCode == HttpStatusCode.RequestTimeout
            || code >= 500;
    }

    private static TimeSpan GetRetryDelay(HttpResponseMessage response, int attempt)
    {
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter is not null)
        {
            if (retryAfter.Delta is { } delta && delta > TimeSpan.Zero)
            {
                return delta > TimeSpan.FromSeconds(30) ? TimeSpan.FromSeconds(30) : delta;
            }

            if (retryAfter.Date is { } date)
            {
                var wait = date - DateTimeOffset.UtcNow;
                if (wait > TimeSpan.Zero)
                {
                    return wait > TimeSpan.FromSeconds(30) ? TimeSpan.FromSeconds(30) : wait;
                }
            }
        }

        var baseDelayMs = 500 * (1 << attempt);
        var jitterMs = Random.Shared.Next(0, 250);
        return TimeSpan.FromMilliseconds(baseDelayMs + jitterMs);
    }

    private static T? Deserialize<T>(string? body, string path)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return default;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(body, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new MaxioApiException(
                502,
                new[] { $"Maxio returned an invalid JSON response for '{path}'." },
                ex);
        }
    }

    private static IReadOnlyList<string> ParseErrors(string? body, int statusCode)
    {
        var errors = new List<string>();

        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var document = JsonDocument.Parse(body);
                if (document.RootElement.ValueKind == JsonValueKind.Object
                    && document.RootElement.TryGetProperty("errors", out var errorsElement))
                {
                    ExtractErrors(errorsElement, errors);
                }
            }
            catch (JsonException)
            {
                var trimmed = body.Trim();
                if (trimmed.Length > 500)
                {
                    trimmed = trimmed[..500];
                }

                if (!string.IsNullOrWhiteSpace(trimmed))
                {
                    errors.Add(trimmed);
                }
            }
        }

        if (errors.Count == 0)
        {
            errors.Add($"Maxio API returned HTTP {statusCode}.");
        }

        return errors;
    }

    private static void ExtractErrors(JsonElement element, List<string> errors)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        var value = item.GetString();
                        if (!string.IsNullOrWhiteSpace(value))
                        {
                            errors.Add(value);
                        }
                    }
                    else if (item.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var property in item.EnumerateObject())
                        {
                            var value = property.Value.ValueKind == JsonValueKind.String
                                ? property.Value.GetString()
                                : property.Value.ToString();
                            if (!string.IsNullOrWhiteSpace(value))
                            {
                                errors.Add(value);
                            }
                        }
                    }
                    else
                    {
                        var value = item.ToString();
                        if (!string.IsNullOrWhiteSpace(value))
                        {
                            errors.Add(value);
                        }
                    }
                }
                break;
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (property.Value.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in property.Value.EnumerateArray())
                        {
                            var value = item.ValueKind == JsonValueKind.String
                                ? item.GetString()
                                : item.ToString();
                            if (!string.IsNullOrWhiteSpace(value))
                            {
                                errors.Add(value);
                            }
                        }
                    }
                    else
                    {
                        var value = property.Value.ValueKind == JsonValueKind.String
                            ? property.Value.GetString()
                            : property.Value.ToString();
                        if (!string.IsNullOrWhiteSpace(value))
                        {
                            errors.Add(value);
                        }
                    }
                }
                break;
            case JsonValueKind.String:
                var message = element.GetString();
                if (!string.IsNullOrWhiteSpace(message))
                {
                    errors.Add(message);
                }
                break;
        }
    }

    public void Dispose()
    {
        _httpClient.Dispose();
        _concurrency.Dispose();
        _siteLock.Dispose();
    }
}

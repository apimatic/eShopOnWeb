using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Thin, strongly-typed wrapper over the documented Maxio Billing API endpoints used
/// by the subscription capability. The API key never leaves this class.
/// </summary>
public interface IMaxioClient
{
    Task<MaxioSite> ReadSiteAsync(CancellationToken cancellationToken);
    Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken);
    Task<MaxioCustomer> CreateCustomerAsync(string firstName, string lastName, string email, string reference,
        string uniquenessToken, CancellationToken cancellationToken);
    Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken);
    Task<MaxioSubscription> ReadSubscriptionAsync(long id, CancellationToken cancellationToken);
    Task<MaxioSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference,
        string paymentCollectionMethod, string uniquenessToken, CancellationToken cancellationToken);
    Task<IReadOnlyList<MaxioProduct>> ListProductsForFamilyAsync(string familyHandle, CancellationToken cancellationToken);
    Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken);
}

/// <summary>
/// Maxio limits concurrency to four in-flight calls per subdomain. This gate is shared
/// by all typed client instances in the process.
/// </summary>
public sealed class MaxioRateLimiter
{
    private readonly SemaphoreSlim _semaphore = new(4, 4);

    public Task WaitAsync(CancellationToken cancellationToken) => _semaphore.WaitAsync(cancellationToken);

    public void Release() => _semaphore.Release();
}

public sealed class MaxioClient : IMaxioClient
{
    private const int MaxPages = 25;
    private const int MaxRetryAttempts = 3;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly MaxioRateLimiter _rateLimiter;
    private readonly ILogger<MaxioClient> _logger;

    public MaxioClient(HttpClient httpClient, MaxioRateLimiter rateLimiter, ILogger<MaxioClient> logger)
    {
        _httpClient = httpClient;
        _rateLimiter = rateLimiter;
        _logger = logger;
    }

    public async Task<MaxioSite> ReadSiteAsync(CancellationToken cancellationToken)
    {
        var envelope = await SendAsync<MaxioSiteEnvelope>(
            HttpMethod.Get, "site.json", payload: null, allowNotFound: false, cancellationToken);
        return envelope?.Site ?? throw new MaxioApiException(HttpStatusCode.OK,
            "Maxio did not return site information.");
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var envelope = await SendAsync<MaxioCustomerEnvelope>(
            HttpMethod.Get,
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}",
            payload: null,
            allowNotFound: true,
            cancellationToken);
        return envelope?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(string firstName, string lastName, string email, string reference,
        string uniquenessToken, CancellationToken cancellationToken)
    {
        var payload = new
        {
            customer = new
            {
                first_name = firstName,
                last_name = lastName,
                email,
                reference
            },
            uniqueness_token = uniquenessToken
        };

        var envelope = await SendAsync<MaxioCustomerEnvelope>(
            HttpMethod.Post, "customers.json", payload, allowNotFound: false, cancellationToken);

        return envelope?.Customer ?? throw new MaxioApiException(HttpStatusCode.OK,
            "Maxio did not return the created customer.");
    }

    public async Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var envelope = await SendAsync<MaxioSubscriptionEnvelope>(
            HttpMethod.Get,
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}",
            payload: null,
            allowNotFound: true,
            cancellationToken);
        return envelope?.Subscription;
    }

    public async Task<MaxioSubscription> ReadSubscriptionAsync(long id, CancellationToken cancellationToken)
    {
        var envelope = await SendAsync<MaxioSubscriptionEnvelope>(
            HttpMethod.Get,
            $"subscriptions/{id}.json",
            payload: null,
            allowNotFound: false,
            cancellationToken);

        return envelope?.Subscription ?? throw new MaxioApiException(HttpStatusCode.OK,
            "Maxio did not return the subscription after creation.");
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference,
        string paymentCollectionMethod, string uniquenessToken, CancellationToken cancellationToken)
    {
        // No payment profile is collected. Invoice/remittance collection is used so Maxio
        // does not try to charge an amount at signup when no card is on file.
        var payload = new
        {
            subscription = new
            {
                customer_id = customerId,
                product_handle = planHandle,
                reference,
                payment_collection_method = paymentCollectionMethod
            },
            uniqueness_token = uniquenessToken
        };

        var envelope = await SendAsync<MaxioSubscriptionEnvelope>(
            HttpMethod.Post, "subscriptions.json", payload, allowNotFound: false, cancellationToken);

        return envelope?.Subscription ?? throw new MaxioApiException(HttpStatusCode.OK,
            "Maxio did not return the created subscription.");
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsForFamilyAsync(string familyHandle, CancellationToken cancellationToken)
    {
        var products = new List<MaxioProduct>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var pageItems = await SendAsync<List<MaxioProductEnvelope>>(
                HttpMethod.Get,
                $"product_families/handle:{Uri.EscapeDataString(familyHandle)}/products.json?page={page}&per_page=200",
                payload: null,
                allowNotFound: false,
                cancellationToken) ?? new List<MaxioProductEnvelope>();
            products.AddRange(pageItems.Where(x => x.Product is not null).Select(x => x.Product!));
            if (pageItems.Count < 200) break;
        }
        return products;
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        var subscriptions = new List<MaxioSubscription>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var pageItems = await SendAsync<List<MaxioSubscriptionEnvelope>>(
                HttpMethod.Get,
                $"customers/{customerId}/subscriptions.json?page={page}&per_page=200",
                payload: null,
                allowNotFound: false,
                cancellationToken) ?? new List<MaxioSubscriptionEnvelope>();
            subscriptions.AddRange(pageItems.Where(x => x.Subscription is not null).Select(x => x.Subscription!));
            if (pageItems.Count < 200) break;
        }
        return subscriptions;
    }

    private async Task<TResponse?> SendAsync<TResponse>(HttpMethod method, string path, object? payload,
        bool allowNotFound, CancellationToken cancellationToken)
        where TResponse : class
    {
        for (var attempt = 1; attempt <= MaxRetryAttempts; attempt++)
        {
            TimeSpan? retryDelay = null;
            await _rateLimiter.WaitAsync(cancellationToken);
            try
            {
                using var request = new HttpRequestMessage(method, path);
                if (payload is not null)
                {
                    request.Content = JsonContent.Create(payload, options: JsonOptions);
                }

                using var response = await _httpClient.SendAsync(request, cancellationToken);
                _logger.LogDebug("Maxio {Method} {Path} returned {StatusCode}", method, path, (int)response.StatusCode);

                if (response.StatusCode == HttpStatusCode.TooManyRequests && attempt < MaxRetryAttempts)
                {
                    retryDelay = GetRetryDelay(response, attempt);
                }
                else
                {
                    var body = await response.Content.ReadAsStringAsync(cancellationToken);

                    if (response.IsSuccessStatusCode)
                    {
                        return string.IsNullOrWhiteSpace(body)
                            ? null
                            : JsonSerializer.Deserialize<TResponse>(body, JsonOptions);
                    }

                    if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
                    {
                        return null;
                    }

                    var errors = ExtractErrors(body);
                    if (response.StatusCode == HttpStatusCode.Conflict || errors.Any(IsDuplicateError))
                    {
                        throw new MaxioConflictException(response.StatusCode,
                            "Maxio rejected the request as a duplicate submission.", errors);
                    }

                    if (response.StatusCode == HttpStatusCode.TooManyRequests)
                    {
                        throw new MaxioRateLimitException("Maxio is rate limiting requests; please try again later.", errors);
                    }

                    throw new MaxioApiException(response.StatusCode,
                        $"Maxio request failed with status {(int)response.StatusCode}.", errors);
                }
            }
            finally
            {
                _rateLimiter.Release();
            }

            if (retryDelay is { } delay)
            {
                _logger.LogWarning("Maxio rate limited {Path}; backing off for {Delay} seconds", path, delay.TotalSeconds);
                await Task.Delay(delay, cancellationToken);
            }
        }

        throw new MaxioRateLimitException("Maxio rate limiting persisted after all retries.");
    }

    private static TimeSpan GetRetryDelay(HttpResponseMessage response, int attempt)
    {
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter?.Delta is { } delta && delta > TimeSpan.Zero)
        {
            return delta > TimeSpan.FromSeconds(120) ? TimeSpan.FromSeconds(120) : delta;
        }

        return TimeSpan.FromSeconds(attempt switch { 1 => 5, 2 => 15, _ => 45 });
    }

    private static IReadOnlyList<string> ExtractErrors(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return Array.Empty<string>();

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.TryGetProperty("errors", out var errors))
            {
                if (errors.ValueKind == JsonValueKind.Array)
                {
                    return errors.EnumerateArray()
                        .Where(x => x.ValueKind == JsonValueKind.String)
                        .Select(x => x.GetString() ?? string.Empty)
                        .Where(x => x.Length > 0)
                        .Take(10)
                        .ToArray();
                }

                if (errors.ValueKind == JsonValueKind.String)
                {
                    return new[] { errors.GetString() ?? string.Empty };
                }

                if (errors.ValueKind == JsonValueKind.Object)
                {
                    return errors.EnumerateObject()
                        .SelectMany(property => property.Value.ValueKind == JsonValueKind.Array
                            ? property.Value.EnumerateArray().Select(ErrorText)
                            : new[] { ErrorText(property.Value) })
                        .Where(x => x.Length > 0)
                        .Take(10)
                        .ToArray();
                }
            }

            if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String)
            {
                return new[] { error.GetString() ?? string.Empty };
            }
        }
        catch (JsonException)
        {
            // Fall through to the raw (truncated) body below.
        }

        return new[] { body.Length > 300 ? body[..300] : body };
    }

    private static string ErrorText(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString() ?? string.Empty,
        JsonValueKind.Number => element.GetRawText(),
        _ => string.Empty
    };

    private static bool IsDuplicateError(string error)
    {
        if (string.IsNullOrWhiteSpace(error)) return false;
        var normalized = error.ToLowerInvariant();
        return normalized.Contains("duplicate", StringComparison.Ordinal)
            || (normalized.Contains("reference", StringComparison.Ordinal)
                && (normalized.Contains("taken", StringComparison.Ordinal)
                    || normalized.Contains("exists", StringComparison.Ordinal)));
    }
}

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

/// <summary>An error returned by the Billing API, preserving the HTTP status for reconciliation.</summary>
public sealed class MaxioApiException : Exception
{
    public MaxioApiException(HttpStatusCode statusCode, string path, IReadOnlyList<string> errors)
        : base($"Maxio {statusCode} for '{path}': {string.Join("; ", errors)}")
    {
        StatusCode = statusCode;
        Path = path;
        Errors = errors;
    }

    public HttpStatusCode StatusCode { get; }
    public string Path { get; }
    public IReadOnlyList<string> Errors { get; }

    /// <summary>
    /// A duplicate submission (uniqueness token) or a uniqueness constraint violation.
    /// The caller must reconcile by reading the resource back, never blindly retry.
    /// </summary>
    public bool IsDuplicate =>
        StatusCode == HttpStatusCode.Conflict ||
        (StatusCode == HttpStatusCode.UnprocessableEntity && Errors.Any(e =>
            e.Contains("duplicate", StringComparison.OrdinalIgnoreCase) ||
            e.Contains("already been taken", StringComparison.OrdinalIgnoreCase) ||
            e.Contains("must be unique", StringComparison.OrdinalIgnoreCase)));
}

/// <summary>
/// Typed client for Maxio Advanced Billing. All Billing API traffic goes through here:
/// Basic authentication, handle-based catalog lookup, duplicate prevention tokens,
/// bounded concurrency and read-back verification live in one place.
/// </summary>
public interface IMaxioClient
{
    Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(string productFamilyHandle, CancellationToken cancellationToken);
    Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken);
    Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerCreate customer, string uniquenessToken, CancellationToken cancellationToken);
    Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(string customerId, CancellationToken cancellationToken);
    Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken);
    Task<MaxioSubscription> CreateSubscriptionAsync(
        string planHandle,
        string customerId,
        string reference,
        string paymentCollectionMethod,
        string uniquenessToken,
        CancellationToken cancellationToken);
    Task<MaxioSubscription?> GetSubscriptionAsync(string subscriptionId, CancellationToken cancellationToken);
}

public sealed class MaxioClient : IMaxioClient
{
    private const int MaxConcurrentCalls = 4; // Billing API limits concurrency per subdomain.
    private const int MaxRetries = 2;
    private const int MaxPageSize = 200;
    private const int MaxPages = 50;

    private static readonly SemaphoreSlim Throttle = new(MaxConcurrentCalls, MaxConcurrentCalls);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioClient> _logger;

    public MaxioClient(HttpClient httpClient, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;

        _options.Validate();
        _httpClient.BaseAddress = new Uri(_options.GetBaseAddress(), UriKind.Absolute);

        // Billing API uses HTTP Basic: API key as username, "X" as password, over TLS.
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ApiKey}:X"));
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _httpClient.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("eShopOnWeb-Subscriptions", "1.0"));
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(string productFamilyHandle, CancellationToken cancellationToken)
    {
        var family = Uri.EscapeDataString($"handle:{productFamilyHandle}");
        var envelopes = await ListPagedAsync<ProductEnvelope>($"product_families/{family}/products.json", cancellationToken);
        return envelopes.Where(e => e.Product is not null).Select(e => e.Product!).ToList();
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var encoded = Uri.EscapeDataString(reference);
        var envelope = await SendAsync<CustomerEnvelope>(
            HttpMethod.Get, $"customers/lookup.json?reference={encoded}", null, cancellationToken, allowNotFound: true);
        return envelope?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerCreate customer, string uniquenessToken, CancellationToken cancellationToken)
    {
        var body = new
        {
            customer = new
            {
                first_name = customer.FirstName,
                last_name = customer.LastName,
                email = customer.Email,
                reference = customer.Reference
            },
            uniqueness_token = uniquenessToken
        };

        var envelope = await SendAsync<CustomerEnvelope>(HttpMethod.Post, "customers.json", body, cancellationToken);
        return envelope?.Customer ?? throw new MaxioApiException(HttpStatusCode.BadGateway, "customers.json", new[] { "Empty customer response" });
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(string customerId, CancellationToken cancellationToken)
    {
        var envelopes = await ListPagedAsync<SubscriptionEnvelope>($"customers/{Uri.EscapeDataString(customerId)}/subscriptions.json", cancellationToken);
        return envelopes.Where(e => e.Subscription is not null).Select(e => e.Subscription!).ToList();
    }

    public async Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var encoded = Uri.EscapeDataString(reference);
        var envelope = await SendAsync<SubscriptionEnvelope>(
            HttpMethod.Get, $"subscriptions/lookup.json?reference={encoded}", null, cancellationToken, allowNotFound: true);
        return envelope?.Subscription;
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(
        string planHandle,
        string customerId,
        string reference,
        string paymentCollectionMethod,
        string uniquenessToken,
        CancellationToken cancellationToken)
    {
        // No card is captured by this flow. Invoice-based collection is deliberate:
        // "automatic" would require a payment profile up front on these plans.
        var body = new
        {
            subscription = new
            {
                product_handle = planHandle,
                customer_id = customerId,
                reference = reference,
                payment_collection_method = paymentCollectionMethod
            },
            uniqueness_token = uniquenessToken
        };

        var envelope = await SendAsync<SubscriptionEnvelope>(HttpMethod.Post, "subscriptions.json", body, cancellationToken);
        return envelope?.Subscription ?? throw new MaxioApiException(HttpStatusCode.BadGateway, "subscriptions.json", new[] { "Empty subscription response" });
    }

    public async Task<MaxioSubscription?> GetSubscriptionAsync(string subscriptionId, CancellationToken cancellationToken)
    {
        var envelope = await SendAsync<SubscriptionEnvelope>(
            HttpMethod.Get, $"subscriptions/{Uri.EscapeDataString(subscriptionId)}.json", null, cancellationToken, allowNotFound: true);
        return envelope?.Subscription;
    }

    private async Task<List<T>> ListPagedAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        var all = new List<T>();

        for (var page = 1; page <= MaxPages; page++)
        {
            var separator = path.Contains('?') ? '&' : '?';
            var batch = await SendAsync<List<T>>(
                HttpMethod.Get, $"{path}{separator}page={page}&per_page={MaxPageSize}", null, cancellationToken) ?? new List<T>();

            if (batch.Count == 0)
            {
                break;
            }

            all.AddRange(batch);
            if (batch.Count < MaxPageSize)
            {
                break;
            }
        }

        return all;
    }

    private async Task<T?> SendAsync<T>(
        HttpMethod method,
        string path,
        object? body,
        CancellationToken cancellationToken,
        bool allowNotFound = false) where T : class
    {
        for (var attempt = 0; ; attempt++)
        {
            string content;
            HttpStatusCode statusCode;
            IEnumerable<string>? retryAfter = null;

            await Throttle.WaitAsync(cancellationToken);
            try
            {
                using var request = new HttpRequestMessage(method, path);
                if (body is not null)
                {
                    request.Content = new StringContent(JsonSerializer.Serialize(body, JsonOptions), Encoding.UTF8, "application/json");
                }

                using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
                statusCode = response.StatusCode;
                content = await response.Content.ReadAsStringAsync(cancellationToken);
                if (response.Headers.RetryAfter is not null)
                {
                    retryAfter = new[] { response.Headers.RetryAfter.ToString() };
                }
            }
            finally
            {
                Throttle.Release();
            }

            if (allowNotFound && statusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            if (ResponseSucceeded(statusCode))
            {
                if (string.IsNullOrWhiteSpace(content))
                {
                    return null;
                }

                try
                {
                    return JsonSerializer.Deserialize<T>(content, JsonOptions);
                }
                catch (JsonException ex)
                {
                    throw new MaxioApiException(statusCode, path, new[] { $"Invalid JSON response: {ex.Message}" });
                }
            }

            if (IsTransient(statusCode) && attempt < MaxRetries)
            {
                var delay = GetRetryDelay(attempt, retryAfter);
                _logger.LogWarning("Maxio {Status} on {Path}; retrying in {Delay}s (attempt {Attempt})",
                    statusCode, path, delay.TotalSeconds, attempt + 1);
                await Task.Delay(delay, cancellationToken);
                continue;
            }

            throw new MaxioApiException(statusCode, path, ParseErrors(content));
        }
    }

    private static bool ResponseSucceeded(HttpStatusCode statusCode) => (int)statusCode >= 200 && (int)statusCode < 300;

    private static bool IsTransient(HttpStatusCode statusCode) =>
        statusCode == HttpStatusCode.TooManyRequests ||
        statusCode == HttpStatusCode.RequestTimeout ||
        (int)statusCode >= 500;

    private static TimeSpan GetRetryDelay(int attempt, IEnumerable<string>? retryAfter)
    {
        var header = retryAfter?.FirstOrDefault();
        if (header is not null && double.TryParse(header, out var seconds) && seconds >= 0)
        {
            return TimeSpan.FromSeconds(Math.Min(seconds, 30));
        }

        return TimeSpan.FromSeconds(Math.Min(2 * Math.Pow(2, attempt), 30));
    }

    private static IReadOnlyList<string> ParseErrors(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return new[] { "No response body" };
        }

        try
        {
            using var document = JsonDocument.Parse(content);
            if (document.RootElement.TryGetProperty("errors", out var errors))
            {
                if (errors.ValueKind == JsonValueKind.Array)
                {
                    return errors.EnumerateArray().Select(e => e.ToString()).ToArray();
                }

                return new[] { errors.ToString() };
            }

            if (document.RootElement.TryGetProperty("error", out var error))
            {
                return new[] { error.ToString() };
            }
        }
        catch (JsonException)
        {
            // Fall through to a bounded raw body, which still helps diagnose failures.
        }

        return new[] { content.Length <= 500 ? content : content[..500] };
    }
}

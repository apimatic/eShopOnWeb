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
using Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.SubscriptionBilling;

internal sealed class MaxioApiClient : IMaxioApiClient
{
    private const int PageSize = 200;
    private const int MaxAttempts = 3;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly IOptions<MaxioOptions> _options;
    private readonly ILogger<MaxioApiClient> _logger;

    public MaxioApiClient(
        HttpClient httpClient,
        IOptions<MaxioOptions> options,
        ILogger<MaxioApiClient> logger)
    {
        _httpClient = httpClient;
        _options = options;
        _logger = logger;
    }

    public async Task<IReadOnlyList<MaxioProduct>> GetProductsForFamilyAsync(
        string productFamilyHandle,
        CancellationToken cancellationToken)
    {
        var products = new List<MaxioProduct>();
        var escapedHandle = Uri.EscapeDataString(productFamilyHandle);

        for (var page = 1; page <= 100; page++)
        {
            var path = $"product_families/handle:{escapedHandle}/products.json?per_page={PageSize}&page={page}";
            var result = await SendAsync(HttpMethod.Get, path, null, cancellationToken);

            if (result.StatusCode == HttpStatusCode.NotFound)
            {
                throw new SubscriptionBillingException(
                    SubscriptionBillingErrorKind.Configuration,
                    $"The configured Maxio product family '{productFamilyHandle}' was not found.",
                    (int)result.StatusCode);
            }

            EnsureSuccess(result);

            var items = Deserialize<List<MaxioProductResponse>>(result.Body)?
                .Select(response => response.Product)
                .Where(product => product is not null)
                .Cast<MaxioProduct>()
                .ToList() ?? new List<MaxioProduct>();

            products.AddRange(items);

            if (items.Count < PageSize)
            {
                break;
            }
        }

        return products;
    }

    public async Task<MaxioProduct?> GetProductByHandleAsync(
        string productHandle,
        CancellationToken cancellationToken)
    {
        var path = $"products/handle/{Uri.EscapeDataString(productHandle)}.json";
        var result = await SendAsync(HttpMethod.Get, path, null, cancellationToken);

        if (result.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        EnsureSuccess(result);

        return Deserialize<MaxioProductResponse>(result.Body)?.Product;
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(
        string reference,
        CancellationToken cancellationToken)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var result = await SendAsync(HttpMethod.Get, path, null, cancellationToken);

        if (result.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        EnsureSuccess(result);

        return Deserialize<MaxioCustomerResponse>(result.Body)?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(
        MaxioCreateCustomerPayload payload,
        CancellationToken cancellationToken)
    {
        var result = await SendAsync(HttpMethod.Post, "customers.json", payload, cancellationToken);
        EnsureSuccess(result);

        var customer = Deserialize<MaxioCustomerResponse>(result.Body)?.Customer;
        if (customer is null)
        {
            throw new SubscriptionBillingException(
                SubscriptionBillingErrorKind.Upstream,
                "Maxio returned an empty response when creating the customer.",
                (int)result.StatusCode);
        }

        return customer;
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(
        long customerId,
        CancellationToken cancellationToken)
    {
        var subscriptions = new List<MaxioSubscription>();

        for (var page = 1; page <= 100; page++)
        {
            var path = $"subscriptions.json?customer_id={customerId}&per_page={PageSize}&page={page}";
            var result = await SendAsync(HttpMethod.Get, path, null, cancellationToken);

            if (result.StatusCode == HttpStatusCode.NotFound)
            {
                return Array.Empty<MaxioSubscription>();
            }

            EnsureSuccess(result);

            var items = Deserialize<List<MaxioSubscriptionResponse>>(result.Body)?
                .Select(response => response.Subscription)
                .Where(subscription => subscription is not null)
                .Cast<MaxioSubscription>()
                .ToList() ?? new List<MaxioSubscription>();

            subscriptions.AddRange(items);

            if (items.Count < PageSize)
            {
                break;
            }
        }

        return subscriptions;
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(
        MaxioCreateSubscriptionPayload payload,
        CancellationToken cancellationToken)
    {
        var result = await SendAsync(HttpMethod.Post, "subscriptions.json", payload, cancellationToken);
        EnsureSuccess(result);

        var subscription = Deserialize<MaxioSubscriptionResponse>(result.Body)?.Subscription;
        if (subscription is null)
        {
            throw new SubscriptionBillingException(
                SubscriptionBillingErrorKind.Upstream,
                "Maxio returned an empty response when creating the subscription.",
                (int)result.StatusCode);
        }

        return subscription;
    }

    private async Task<MaxioHttpResult> SendAsync(
        HttpMethod method,
        string relativePath,
        object? payload,
        CancellationToken cancellationToken)
    {
        var options = _options.Value;
        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            throw new SubscriptionBillingException(
                SubscriptionBillingErrorKind.Configuration,
                "Maxio billing is not configured. Set the Maxio:ApiKey configuration value.");
        }

        var bodyJson = payload is null ? null : JsonSerializer.Serialize(payload, JsonOptions);

        for (var attempt = 1; ; attempt++)
        {
            using var request = new HttpRequestMessage(method, relativePath);
            request.Headers.Authorization = new AuthenticationHeaderValue(
                "Basic",
                Convert.ToBase64String(Encoding.ASCII.GetBytes($"{options.ApiKey}:x")));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.UserAgent.ParseAdd("eShopOnWeb-SubscriptionBilling/1.0");

            if (bodyJson is not null)
            {
                request.Content = new StringContent(bodyJson, Encoding.UTF8, "application/json");
            }

            try
            {
                using var response = await _httpClient.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken);

                if (IsTransient(response.StatusCode) && attempt < MaxAttempts)
                {
                    var delay = GetRetryDelay(response, attempt);
                    _logger.LogWarning(
                        "Maxio API {Method} {Path} returned {StatusCode}; retrying in {Delay} (attempt {Attempt} of {MaxAttempts}).",
                        method,
                        relativePath,
                        (int)response.StatusCode,
                        delay,
                        attempt + 1,
                        MaxAttempts);

                    await Task.Delay(delay, cancellationToken);
                    continue;
                }

                var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
                return new MaxioHttpResult(response.StatusCode, responseBody);
            }
            catch (HttpRequestException ex) when (attempt < MaxAttempts)
            {
                var delay = TimeSpan.FromMilliseconds(200 * attempt);
                _logger.LogWarning(
                    ex,
                    "Maxio API {Method} {Path} failed with a network error; retrying in {Delay} (attempt {Attempt} of {MaxAttempts}).",
                    method,
                    relativePath,
                    delay,
                    attempt + 1,
                    MaxAttempts);

                await Task.Delay(delay, cancellationToken);
            }
            catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested && attempt < MaxAttempts)
            {
                var delay = TimeSpan.FromMilliseconds(200 * attempt);
                _logger.LogWarning(
                    ex,
                    "Maxio API {Method} {Path} timed out; retrying in {Delay} (attempt {Attempt} of {MaxAttempts}).",
                    method,
                    relativePath,
                    delay,
                    attempt + 1,
                    MaxAttempts);

                await Task.Delay(delay, cancellationToken);
            }
            catch (HttpRequestException ex)
            {
                throw new SubscriptionBillingException(
                    SubscriptionBillingErrorKind.Upstream,
                    "Unable to reach Maxio. Please try again later.",
                    innerException: ex);
            }
            catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                throw new SubscriptionBillingException(
                    SubscriptionBillingErrorKind.Upstream,
                    "The request to Maxio timed out. Please try again later.",
                    innerException: ex);
            }
        }
    }

    private static bool IsTransient(HttpStatusCode statusCode)
    {
        return statusCode == (HttpStatusCode)429 || (int)statusCode >= 500;
    }

    private static TimeSpan GetRetryDelay(HttpResponseMessage response, int attempt)
    {
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter?.Delta is { } delta && delta > TimeSpan.Zero)
        {
            return delta > TimeSpan.FromSeconds(5) ? TimeSpan.FromSeconds(5) : delta;
        }

        if (retryAfter?.Date is { } date)
        {
            var until = date - DateTimeOffset.UtcNow;
            if (until > TimeSpan.Zero)
            {
                return until > TimeSpan.FromSeconds(5) ? TimeSpan.FromSeconds(5) : until;
            }
        }

        return TimeSpan.FromMilliseconds(200 * attempt);
    }

    private static void EnsureSuccess(MaxioHttpResult result)
    {
        if ((int)result.StatusCode >= 200 && (int)result.StatusCode < 300)
        {
            return;
        }

        var message = ExtractErrors(result.Body)
            ?? $"Maxio API request failed with HTTP status {(int)result.StatusCode}.";

        if (result.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            message = "Maxio authentication failed. Verify the configured Maxio:ApiKey.";
        }

        throw new SubscriptionBillingException(
            MapErrorKind(result.StatusCode),
            message,
            (int)result.StatusCode);
    }

    private static SubscriptionBillingErrorKind MapErrorKind(HttpStatusCode statusCode)
    {
        return statusCode switch
        {
            HttpStatusCode.BadRequest => SubscriptionBillingErrorKind.Unprocessable,
            HttpStatusCode.UnprocessableEntity => SubscriptionBillingErrorKind.Unprocessable,
            HttpStatusCode.NotFound => SubscriptionBillingErrorKind.NotFound,
            HttpStatusCode.Conflict => SubscriptionBillingErrorKind.Conflict,
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => SubscriptionBillingErrorKind.Upstream,
            _ => SubscriptionBillingErrorKind.Upstream
        };
    }

    private static string? ExtractErrors(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("errors", out var errors))
            {
                var messages = new List<string>();
                CollectErrorMessages(errors, messages);
                if (messages.Count > 0)
                {
                    return string.Join("; ", messages);
                }
            }
        }
        catch (JsonException)
        {
        }

        var trimmed = body.Trim();
        return trimmed.Length > 1000 ? trimmed[..1000] : trimmed;
    }

    private static void CollectErrorMessages(JsonElement element, List<string> messages)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                var value = element.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    messages.Add(value);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    CollectErrorMessages(item, messages);
                }
                break;
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (property.Value.ValueKind == JsonValueKind.String)
                    {
                        messages.Add($"{property.Name}: {property.Value.GetString()}");
                    }
                    else
                    {
                        CollectErrorMessages(property.Value, messages);
                    }
                }
                break;
        }
    }

    private static T? Deserialize<T>(string? body) where T : class
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        return JsonSerializer.Deserialize<T>(body, JsonOptions);
    }

    private sealed class MaxioHttpResult
    {
        public MaxioHttpResult(HttpStatusCode statusCode, string body)
        {
            StatusCode = statusCode;
            Body = body;
        }

        public HttpStatusCode StatusCode { get; }
        public string Body { get; }
    }
}

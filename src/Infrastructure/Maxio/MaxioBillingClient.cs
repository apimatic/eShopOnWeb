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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioBillingClient : IMaxioBillingClient
{
    private const int MaxRateLimitAttempts = 3;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioBillingClient> _logger;

    public MaxioBillingClient(
        HttpClient httpClient,
        IOptions<MaxioOptions> options,
        ILogger<MaxioBillingClient> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<MaxioProduct>> GetProductsForFamilyAsync(
        string familyHandle,
        CancellationToken cancellationToken = default)
    {
        const int perPage = 200;
        var products = new List<MaxioProduct>();

        for (var page = 1; ; page++)
        {
            var path = $"product_families/handle:{Uri.EscapeDataString(familyHandle)}/products.json" +
                       $"?page={page}&per_page={perPage}";
            var pageItems = await SendAsync<List<MaxioProductEnvelope>>(
                HttpMethod.Get, path, null, cancellationToken).ConfigureAwait(false);

            var pageProducts = pageItems
                .Where(item => item.Product is not null)
                .Select(item => item.Product!)
                .ToList();

            products.AddRange(pageProducts);

            if (pageProducts.Count < perPage)
            {
                break;
            }
        }

        return products;
    }

    public async Task<MaxioProduct?> GetProductByHandleAsync(
        string productHandle,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var path = $"products/handle/{Uri.EscapeDataString(productHandle)}.json";
            var envelope = await SendAsync<MaxioProductEnvelope>(
                HttpMethod.Get, path, null, cancellationToken).ConfigureAwait(false);
            return envelope.Product;
        }
        catch (MaxioApiException ex) when (ex.StatusCode == (int)HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(
        string reference,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
            var envelope = await SendAsync<MaxioCustomerEnvelope>(
                HttpMethod.Get, path, null, cancellationToken).ConfigureAwait(false);
            return envelope.Customer;
        }
        catch (MaxioApiException ex) when (ex.StatusCode == (int)HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(
        string reference,
        string firstName,
        string lastName,
        string email,
        string uniquenessToken,
        CancellationToken cancellationToken = default)
    {
        var request = new MaxioCreateCustomerRequest
        {
            Customer = new MaxioCreateCustomer
            {
                FirstName = firstName,
                LastName = lastName,
                Email = email,
                Reference = reference
            },
            UniquenessToken = uniquenessToken
        };

        var envelope = await SendAsync<MaxioCustomerEnvelope>(
            HttpMethod.Post, "customers.json", request, cancellationToken).ConfigureAwait(false);

        return envelope.Customer
               ?? throw new MaxioApiException(500, "Maxio did not return a customer when creating one.");
    }

    public async Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(
        string reference,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var path = $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";
            var envelope = await SendAsync<MaxioSubscriptionEnvelope>(
                HttpMethod.Get, path, null, cancellationToken).ConfigureAwait(false);
            return envelope.Subscription;
        }
        catch (MaxioApiException ex) when (ex.StatusCode == (int)HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(
        string productHandle,
        int customerId,
        string reference,
        string paymentCollectionMethod,
        string uniquenessToken,
        CancellationToken cancellationToken = default)
    {
        var request = new MaxioCreateSubscriptionRequest
        {
            Subscription = new MaxioCreateSubscription
            {
                ProductHandle = productHandle,
                CustomerId = customerId,
                Reference = reference,
                PaymentCollectionMethod = paymentCollectionMethod
            },
            UniquenessToken = uniquenessToken
        };

        var envelope = await SendAsync<MaxioSubscriptionEnvelope>(
            HttpMethod.Post, "subscriptions.json", request, cancellationToken).ConfigureAwait(false);

        return envelope.Subscription
               ?? throw new MaxioApiException(500, "Maxio did not return a subscription when creating one.");
    }

    public async Task<IReadOnlyList<MaxioSubscription>> GetCustomerSubscriptionsAsync(
        int customerId,
        CancellationToken cancellationToken = default)
    {
        var path = $"customers/{customerId}/subscriptions.json?per_page=200";
        var items = await SendAsync<List<MaxioSubscriptionEnvelope>>(
            HttpMethod.Get, path, null, cancellationToken).ConfigureAwait(false);

        return items
            .Where(item => item.Subscription is not null)
            .Select(item => item.Subscription!)
            .ToList();
    }

    private async Task<T> SendAsync<T>(
        HttpMethod method,
        string relativePath,
        object? body,
        CancellationToken cancellationToken)
    {
        _options.EnsureApiKey();
        var baseUri = _options.ResolveBaseUrl();
        var uri = new Uri(baseUri, relativePath.TrimStart('/'));
        var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_options.ApiKey}:X"));

        for (var attempt = 1; ; attempt++)
        {
            using var request = new HttpRequestMessage(method, uri);
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
            request.Headers.Accept.ParseAdd("application/json");

            if (body is not null)
            {
                var json = JsonSerializer.Serialize(body, JsonOptions);
                request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            }

            using var response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            var content = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            if (response.IsSuccessStatusCode)
            {
                if (string.IsNullOrWhiteSpace(content))
                {
                    throw new MaxioApiException((int)response.StatusCode, "Maxio returned an empty response.");
                }

                var result = JsonSerializer.Deserialize<T>(content, JsonOptions);
                if (result is null)
                {
                    throw new MaxioApiException((int)response.StatusCode, "Maxio returned an invalid JSON response.");
                }

                return result;
            }

            if (response.StatusCode == HttpStatusCode.TooManyRequests && attempt < MaxRateLimitAttempts)
            {
                var delay = GetRetryDelay(response, attempt);
                _logger.LogWarning(
                    "Maxio rate limit reached for {Method} {Path}; retrying attempt {Attempt} in {Delay}.",
                    method, relativePath, attempt + 1, delay);
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                continue;
            }

            var errorMessage = ExtractErrorMessage(content, response.StatusCode);
            _logger.LogWarning(
                "Maxio API request {Method} {Path} failed with {StatusCode}: {Error}",
                method, relativePath, (int)response.StatusCode, errorMessage);

            throw new MaxioApiException((int)response.StatusCode, errorMessage);
        }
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
            var wait = date - DateTimeOffset.UtcNow;
            if (wait > TimeSpan.Zero)
            {
                return wait > TimeSpan.FromSeconds(5) ? TimeSpan.FromSeconds(5) : wait;
            }
        }

        var seconds = Math.Min(5, Math.Pow(2, attempt - 1));
        return TimeSpan.FromSeconds(seconds);
    }

    private static string ExtractErrorMessage(string content, HttpStatusCode statusCode)
    {
        if (!string.IsNullOrWhiteSpace(content))
        {
            try
            {
                using var document = JsonDocument.Parse(content);
                if (document.RootElement.ValueKind == JsonValueKind.Object &&
                    document.RootElement.TryGetProperty("errors", out var errors))
                {
                    var parts = new List<string>();
                    CollectErrorParts(errors, parts);
                    if (parts.Count > 0)
                    {
                        return $"Maxio API returned {(int)statusCode} ({statusCode}): {string.Join("; ", parts)}";
                    }
                }
            }
            catch (JsonException)
            {
            }

            var trimmed = content.Length > 1000 ? content[..1000] : content;
            return $"Maxio API returned {(int)statusCode} ({statusCode}): {trimmed}";
        }

        return $"Maxio API returned {(int)statusCode} ({statusCode}).";
    }

    private static void CollectErrorParts(JsonElement element, List<string> parts)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                var value = element.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    parts.Add(value);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    CollectErrorParts(item, parts);
                }
                break;
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    CollectErrorParts(property.Value, parts);
                }
                break;
        }
    }
}

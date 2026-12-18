using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioApiClient : IMaxioApiClient
{
    private const int MaxAttempts = 3;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly MaxioConcurrencyLimiter _concurrencyLimiter;
    private readonly ILogger<MaxioApiClient> _logger;

    public MaxioApiClient(
        HttpClient httpClient,
        MaxioConcurrencyLimiter concurrencyLimiter,
        ILogger<MaxioApiClient> logger)
    {
        _httpClient = httpClient;
        _concurrencyLimiter = concurrencyLimiter;
        _logger = logger;
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(
        string reference,
        CancellationToken cancellationToken = default)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        using var response = await SendWithRetryAsync(
            () => new HttpRequestMessage(HttpMethod.Get, path),
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        var content = await ReadContentOrThrowAsync(response, cancellationToken);
        var parsed = JsonSerializer.Deserialize<MaxioCustomerResponse>(content, JsonOptions);
        return parsed?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(
        MaxioCustomerCreateInput input,
        string uniquenessToken,
        CancellationToken cancellationToken = default)
    {
        var payload = new MaxioCreateCustomerEnvelope
        {
            Customer = new MaxioCreateCustomerPayload
            {
                FirstName = input.FirstName,
                LastName = input.LastName,
                Email = input.Email,
                Reference = input.Reference
            },
            UniquenessToken = uniquenessToken
        };
        var json = JsonSerializer.Serialize(payload, JsonOptions);

        using var response = await SendWithRetryAsync(
            () => CreateJsonRequest(HttpMethod.Post, "customers.json", json),
            cancellationToken);

        var content = await ReadContentOrThrowAsync(response, cancellationToken);
        var parsed = JsonSerializer.Deserialize<MaxioCustomerResponse>(content, JsonOptions);
        return parsed?.Customer
            ?? throw new MaxioApiException((int)HttpStatusCode.BadGateway, "Maxio returned an empty customer response.");
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsForFamilyAsync(
        string productFamilyHandle,
        CancellationToken cancellationToken = default)
    {
        var path = $"product_families/handle:{Uri.EscapeDataString(productFamilyHandle)}/products.json?per_page=200";
        using var response = await SendWithRetryAsync(
            () => new HttpRequestMessage(HttpMethod.Get, path),
            cancellationToken);

        var content = await ReadContentOrThrowAsync(response, cancellationToken);
        var parsed = JsonSerializer.Deserialize<List<MaxioProductResponse>>(content, JsonOptions);
        var products = new List<MaxioProduct>();
        if (parsed is not null)
        {
            foreach (var item in parsed)
            {
                if (item.Product is not null)
                {
                    products.Add(item.Product);
                }
            }
        }

        return products;
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(
        int customerId,
        CancellationToken cancellationToken = default)
    {
        var path = $"customers/{customerId}/subscriptions.json?per_page=200";
        using var response = await SendWithRetryAsync(
            () => new HttpRequestMessage(HttpMethod.Get, path),
            cancellationToken);

        var content = await ReadContentOrThrowAsync(response, cancellationToken);
        var parsed = JsonSerializer.Deserialize<List<MaxioSubscriptionResponse>>(content, JsonOptions);
        var subscriptions = new List<MaxioSubscription>();
        if (parsed is not null)
        {
            foreach (var item in parsed)
            {
                if (item.Subscription is not null)
                {
                    subscriptions.Add(item.Subscription);
                }
            }
        }

        return subscriptions;
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(
        MaxioSubscriptionCreateInput input,
        string uniquenessToken,
        CancellationToken cancellationToken = default)
    {
        var payload = new MaxioCreateSubscriptionEnvelope
        {
            Subscription = new MaxioCreateSubscriptionPayload
            {
                ProductHandle = input.ProductHandle,
                CustomerId = input.CustomerId,
                Reference = input.Reference,
                PaymentCollectionMethod = input.PaymentCollectionMethod
            },
            UniquenessToken = uniquenessToken
        };
        var json = JsonSerializer.Serialize(payload, JsonOptions);

        using var response = await SendWithRetryAsync(
            () => CreateJsonRequest(HttpMethod.Post, "subscriptions.json", json),
            cancellationToken);

        var content = await ReadContentOrThrowAsync(response, cancellationToken);
        var parsed = JsonSerializer.Deserialize<MaxioSubscriptionResponse>(content, JsonOptions);
        return parsed?.Subscription
            ?? throw new MaxioApiException((int)HttpStatusCode.BadGateway, "Maxio returned an empty subscription response.");
    }

    public async Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(
        string reference,
        CancellationToken cancellationToken = default)
    {
        var path = $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";
        using var response = await SendWithRetryAsync(
            () => new HttpRequestMessage(HttpMethod.Get, path),
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        var content = await ReadContentOrThrowAsync(response, cancellationToken);
        var parsed = JsonSerializer.Deserialize<MaxioSubscriptionResponse>(content, JsonOptions);
        return parsed?.Subscription;
    }

    private async Task<HttpResponseMessage> SendWithRetryAsync(
        Func<HttpRequestMessage> requestFactory,
        CancellationToken cancellationToken)
    {
        Exception? lastException = null;

        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            using var lease = await _concurrencyLimiter.AcquireAsync(cancellationToken);
            HttpRequestMessage? request = null;

            try
            {
                request = requestFactory();
                var response = await _httpClient.SendAsync(request, cancellationToken);

                if (ShouldRetry(response.StatusCode) && attempt < MaxAttempts - 1)
                {
                    var statusCode = response.StatusCode;
                    var delay = GetRetryDelay(response, attempt);
                    response.Dispose();
                    _logger.LogWarning(
                        "Maxio API returned {StatusCode}; retrying attempt {Attempt} after {DelayMs} ms.",
                        (int)statusCode,
                        attempt + 2,
                        (int)delay.TotalMilliseconds);
                    await Task.Delay(delay, cancellationToken);
                    continue;
                }

                return response;
            }
            catch (HttpRequestException ex)
            {
                lastException = ex;
                if (attempt >= MaxAttempts - 1)
                {
                    break;
                }

                var delay = GetRetryDelay(attempt);
                _logger.LogWarning(
                    ex,
                    "Maxio API request failed; retrying attempt {Attempt} after {DelayMs} ms.",
                    attempt + 2,
                    (int)delay.TotalMilliseconds);
                await Task.Delay(delay, cancellationToken);
            }
            catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                lastException = ex;
                if (attempt >= MaxAttempts - 1)
                {
                    break;
                }

                var delay = GetRetryDelay(attempt);
                _logger.LogWarning(
                    ex,
                    "Maxio API request timed out; retrying attempt {Attempt} after {DelayMs} ms.",
                    attempt + 2,
                    (int)delay.TotalMilliseconds);
                await Task.Delay(delay, cancellationToken);
            }
            finally
            {
                request?.Dispose();
            }
        }

        throw new MaxioApiException(
            (int)HttpStatusCode.ServiceUnavailable,
            lastException?.Message ?? "Maxio API request failed after retries.");
    }

    private static bool ShouldRetry(HttpStatusCode statusCode)
    {
        return statusCode == HttpStatusCode.TooManyRequests || (int)statusCode >= 500;
    }

    private static TimeSpan GetRetryDelay(HttpResponseMessage response, int attempt)
    {
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter?.Delta is { } delta && delta > TimeSpan.Zero)
        {
            return delta > TimeSpan.FromSeconds(10) ? TimeSpan.FromSeconds(10) : delta;
        }

        if (retryAfter?.Date is { } date)
        {
            var until = date - DateTimeOffset.UtcNow;
            if (until > TimeSpan.Zero)
            {
                return until > TimeSpan.FromSeconds(10) ? TimeSpan.FromSeconds(10) : until;
            }
        }

        return GetRetryDelay(attempt);
    }

    private static TimeSpan GetRetryDelay(int attempt)
    {
        return TimeSpan.FromMilliseconds(500 * Math.Pow(2, attempt) + Random.Shared.Next(0, 200));
    }

    private static HttpRequestMessage CreateJsonRequest(HttpMethod method, string path, string json)
    {
        return new HttpRequestMessage(method, path)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }

    private static async Task<string> ReadContentOrThrowAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw CreateException(response.StatusCode, content);
        }

        return content;
    }

    private static MaxioApiException CreateException(HttpStatusCode statusCode, string content)
    {
        var errors = new List<string>();

        if (!string.IsNullOrWhiteSpace(content))
        {
            try
            {
                using var document = JsonDocument.Parse(content);
                if (document.RootElement.TryGetProperty("errors", out var errorsElement))
                {
                    CollectErrors(errorsElement, errors);
                }
                else if (document.RootElement.TryGetProperty("message", out var messageElement) &&
                         messageElement.ValueKind == JsonValueKind.String)
                {
                    errors.Add(messageElement.GetString() ?? string.Empty);
                }
            }
            catch (JsonException)
            {
                errors.Add(content.Length <= 500 ? content : content[..500]);
            }
        }

        if (errors.Count == 0)
        {
            errors.Add($"Maxio API returned HTTP {(int)statusCode} ({statusCode}).");
        }

        return new MaxioApiException((int)statusCode, errors);
    }

    private static void CollectErrors(JsonElement errorsElement, List<string> errors)
    {
        if (errorsElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in errorsElement.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    errors.Add(item.GetString() ?? string.Empty);
                }
                else if (item.ValueKind == JsonValueKind.Object)
                {
                    foreach (var property in item.EnumerateObject())
                    {
                        errors.Add(property.Value.ValueKind == JsonValueKind.String
                            ? property.Value.GetString() ?? string.Empty
                            : property.Value.ToString());
                    }
                }
                else
                {
                    errors.Add(item.ToString());
                }
            }
        }
        else if (errorsElement.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in errorsElement.EnumerateObject())
            {
                errors.Add(property.Value.ValueKind == JsonValueKind.String
                    ? property.Value.GetString() ?? string.Empty
                    : property.Value.ToString());
            }
        }
        else if (errorsElement.ValueKind == JsonValueKind.String)
        {
            errors.Add(errorsElement.GetString() ?? string.Empty);
        }
    }
}

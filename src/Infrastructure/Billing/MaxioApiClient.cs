using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioApiClient
{
    private const int MaxAttempts = 3;
    private static readonly SemaphoreSlim ConcurrencyLimiter = new(4, 4);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly IOptions<MaxioOptions> _options;
    private readonly ILogger<MaxioApiClient> _logger;

    public MaxioApiClient(HttpClient httpClient, IOptions<MaxioOptions> options, ILogger<MaxioApiClient> logger)
    {
        _httpClient = httpClient;
        _options = options;
        _logger = logger;
    }

    internal async Task<IReadOnlyList<MaxioProduct>> GetFamilyProductsAsync(string familyHandle, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(familyHandle))
        {
            throw new BillingConfigurationException("Maxio:ProductFamilyHandle is not configured.");
        }

        var path = $"product_families/handle:{Uri.EscapeDataString(familyHandle.Trim())}/products.json";
        using var response = await SendWithRetryAsync(HttpMethod.Get, path, null, "list products for product family", cancellationToken);
        var envelopes = await DeserializeAsync<List<MaxioProductEnvelope>>(response, cancellationToken) ?? new List<MaxioProductEnvelope>();
        return envelopes.Where(envelope => envelope.Product != null).Select(envelope => envelope.Product!).ToList();
    }

    internal async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        try
        {
            using var response = await SendWithRetryAsync(HttpMethod.Get, path, null, "find customer by reference", cancellationToken);
            var envelope = await DeserializeAsync<MaxioCustomerEnvelope>(response, cancellationToken);
            return envelope?.Customer;
        }
        catch (MaxioApiException exception) when (exception.StatusCode == 404)
        {
            return null;
        }
    }

    internal async Task<MaxioCustomer> CreateCustomerAsync(string reference, string firstName, string lastName, string email, CancellationToken cancellationToken)
    {
        var request = new CreateCustomerRequest
        {
            Customer = new CreateCustomerPayload
            {
                Reference = reference,
                FirstName = firstName,
                LastName = lastName,
                Email = email
            }
        };
        var json = JsonSerializer.Serialize(request, JsonOptions);
        using var response = await SendWithRetryAsync(HttpMethod.Post, "customers.json", json, "create customer", cancellationToken);
        var envelope = await DeserializeAsync<MaxioCustomerEnvelope>(response, cancellationToken);
        return envelope?.Customer
            ?? throw new MaxioApiException(502, new[] { "Maxio returned an empty customer response." }, "create customer");
    }

    internal async Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";
        try
        {
            using var response = await SendWithRetryAsync(HttpMethod.Get, path, null, "find subscription by reference", cancellationToken);
            var envelope = await DeserializeAsync<MaxioSubscriptionEnvelope>(response, cancellationToken);
            return envelope?.Subscription;
        }
        catch (MaxioApiException exception) when (exception.StatusCode == 404)
        {
            return null;
        }
    }

    internal async Task<MaxioSubscription> CreateSubscriptionAsync(
        string productHandle,
        long customerId,
        string reference,
        string paymentCollectionMethod,
        string uniquenessToken,
        CancellationToken cancellationToken)
    {
        var request = new CreateSubscriptionRequest
        {
            Subscription = new CreateSubscriptionPayload
            {
                ProductHandle = productHandle,
                CustomerId = customerId,
                Reference = reference,
                PaymentCollectionMethod = paymentCollectionMethod
            },
            UniquenessToken = uniquenessToken
        };
        var json = JsonSerializer.Serialize(request, JsonOptions);
        using var response = await SendWithRetryAsync(HttpMethod.Post, "subscriptions.json", json, "create subscription", cancellationToken);
        var envelope = await DeserializeAsync<MaxioSubscriptionEnvelope>(response, cancellationToken);
        return envelope?.Subscription
            ?? throw new MaxioApiException(502, new[] { "Maxio returned an empty subscription response." }, "create subscription");
    }

    internal async Task<IReadOnlyList<MaxioSubscription>> GetCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        var path = $"customers/{customerId}/subscriptions.json";
        using var response = await SendWithRetryAsync(HttpMethod.Get, path, null, "list customer subscriptions", cancellationToken);
        var envelopes = await DeserializeAsync<List<MaxioSubscriptionEnvelope>>(response, cancellationToken) ?? new List<MaxioSubscriptionEnvelope>();
        return envelopes.Where(envelope => envelope.Subscription != null).Select(envelope => envelope.Subscription!).ToList();
    }

    private async Task<HttpResponseMessage> SendWithRetryAsync(
        HttpMethod method,
        string relativePath,
        string? jsonBody,
        string operation,
        CancellationToken cancellationToken)
    {
        var options = _options.Value;
        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            throw new BillingConfigurationException("Maxio:ApiKey is not configured.");
        }

        Uri requestUri;
        try
        {
            requestUri = new Uri(options.GetApiBaseUrl() + relativePath.TrimStart('/'));
        }
        catch (Exception exception) when (exception is UriFormatException or InvalidOperationException)
        {
            throw new BillingConfigurationException($"Maxio API base address is invalid: {exception.Message}");
        }

        var authorization = new AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(Encoding.ASCII.GetBytes($"{options.ApiKey}:X")));

        Exception? lastTransportException = null;
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            HttpResponseMessage? response = null;

            await ConcurrencyLimiter.WaitAsync(cancellationToken);
            try
            {
                using var request = new HttpRequestMessage(method, requestUri);
                request.Headers.Authorization = authorization;
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                if (jsonBody != null)
                {
                    request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
                }

                response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
            {
                lastTransportException = exception;
                _logger.LogWarning(exception, "Maxio {Operation} attempt {Attempt} failed with a transport error", operation, attempt);
            }
            finally
            {
                ConcurrencyLimiter.Release();
            }

            if (response is not null)
            {
                if (response.IsSuccessStatusCode)
                {
                    return response;
                }

                var statusCode = (int)response.StatusCode;
                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                var retryable = statusCode == 408 || statusCode == 429 || statusCode >= 500;

                if (!retryable || attempt == MaxAttempts)
                {
                    response.Dispose();
                    throw new MaxioApiException(statusCode, ExtractErrorMessages(body, statusCode), operation);
                }

                var retryDelay = GetRetryDelay(response, attempt);
                response.Dispose();
                _logger.LogWarning(
                    "Maxio {Operation} attempt {Attempt} returned {StatusCode}; retrying after {Delay}",
                    operation,
                    attempt,
                    statusCode,
                    retryDelay);
                await Task.Delay(retryDelay, cancellationToken);
                continue;
            }

            if (attempt == MaxAttempts)
            {
                break;
            }

            await Task.Delay(GetBackoffDelay(attempt), cancellationToken);
        }

        var message = lastTransportException?.Message ?? "Maxio API request failed.";
        throw new MaxioApiException(503, new[] { message }, operation, lastTransportException);
    }

    private static async Task<T?> DeserializeAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions, cancellationToken);
    }

    private static IReadOnlyList<string> ExtractErrorMessages(string? body, int statusCode)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return new[] { $"Maxio API returned HTTP {statusCode}." };
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("errors", out var errors))
            {
                if (errors.ValueKind == JsonValueKind.Array)
                {
                    return errors.EnumerateArray()
                        .Select(error => error.ValueKind == JsonValueKind.String ? error.GetString()! : error.GetRawText())
                        .Where(message => !string.IsNullOrWhiteSpace(message))
                        .ToList();
                }

                if (errors.ValueKind == JsonValueKind.Object)
                {
                    return errors.EnumerateObject()
                        .Select(property => $"{property.Name}: {property.Value}")
                        .ToList();
                }

                if (errors.ValueKind == JsonValueKind.String)
                {
                    return new[] { errors.GetString()! };
                }
            }
        }
        catch (JsonException)
        {
        }

        return new[] { body.Length > 500 ? body[..500] : body };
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
            var untilDate = date - DateTimeOffset.UtcNow;
            if (untilDate > TimeSpan.Zero)
            {
                return untilDate > TimeSpan.FromSeconds(10) ? TimeSpan.FromSeconds(10) : untilDate;
            }
        }

        return GetBackoffDelay(attempt);
    }

    private static TimeSpan GetBackoffDelay(int attempt)
    {
        var milliseconds = Math.Min(5000, 250 * Math.Pow(2, attempt - 1)) + Random.Shared.Next(0, 100);
        return TimeSpan.FromMilliseconds(milliseconds);
    }
}

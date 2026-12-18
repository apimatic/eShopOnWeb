using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioBillingClient : IMaxioBillingClient
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioBillingClient> _logger;

    public MaxioBillingClient(
        HttpClient httpClient,
        IOptions<MaxioSettings> settings,
        ILogger<MaxioBillingClient> logger)
    {
        _httpClient = httpClient;
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsForFamilyAsync(string productFamilyHandle, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(productFamilyHandle))
        {
            throw new InvalidOperationException("Maxio:ProductFamilyHandle is not configured.");
        }

        var path = $"product_families/handle:{Uri.EscapeDataString(productFamilyHandle.Trim())}/products.json?per_page=200";
        using var document = await SendAsync(HttpMethod.Get, path, null, cancellationToken);
        return ParseEnvelopeList<MaxioProduct>(document.RootElement, "product");
    }

    public async Task<MaxioCustomer?> GetCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(reference))
        {
            throw new ArgumentException("Customer reference is required.", nameof(reference));
        }

        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        try
        {
            using var document = await SendAsync(HttpMethod.Get, path, null, cancellationToken);
            return ParseEnvelope<MaxioCustomer>(document.RootElement, "customer");
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomerRequest request, CancellationToken cancellationToken = default)
    {
        using var document = await SendAsync(HttpMethod.Post, "customers.json", request, cancellationToken);
        return ParseEnvelope<MaxioCustomer>(document.RootElement, "customer");
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        var path = $"customers/{customerId}/subscriptions.json?per_page=200";
        using var document = await SendAsync(HttpMethod.Get, path, null, cancellationToken);
        return ParseEnvelopeList<MaxioSubscription>(document.RootElement, "subscription");
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscriptionRequest request, CancellationToken cancellationToken = default)
    {
        using var document = await SendAsync(HttpMethod.Post, "subscriptions.json", request, cancellationToken);
        return ParseEnvelope<MaxioSubscription>(document.RootElement, "subscription");
    }

    private async Task<JsonDocument> SendAsync(HttpMethod method, string relativePath, object? payload, CancellationToken cancellationToken)
    {
        _settings.EnsureApiKeyConfigured();
        var baseUri = _settings.GetBaseUri();
        var requestUri = new Uri(baseUri, relativePath.TrimStart('/'));

        const int maxAttempts = 3;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            using var request = new HttpRequestMessage(method, requestUri);
            request.Headers.Authorization = new AuthenticationHeaderValue(
                "Basic",
                Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_settings.ApiKey}:X")));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            if (payload is not null)
            {
                request.Content = JsonContent.Create(payload, options: SerializerOptions);
            }

            HttpResponseMessage? response = null;
            try
            {
                response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                var body = await response.Content.ReadAsStringAsync(cancellationToken);

                if (response.IsSuccessStatusCode)
                {
                    return string.IsNullOrWhiteSpace(body)
                        ? JsonDocument.Parse("{}")
                        : JsonDocument.Parse(body);
                }

                if (IsRetryable(response.StatusCode) && attempt < maxAttempts)
                {
                    var delay = GetRetryDelay(response, attempt);
                    _logger.LogWarning(
                        "Maxio request {Method} {Path} returned {StatusCode}; retrying in {Delay} ms (attempt {Attempt}/{MaxAttempts}).",
                        method, relativePath, (int)response.StatusCode, delay.TotalMilliseconds, attempt, maxAttempts);
                    await Task.Delay(delay, cancellationToken);
                    continue;
                }

                throw new MaxioApiException(response.StatusCode, ExtractError(body), body);
            }
            catch (HttpRequestException ex) when (method == HttpMethod.Get && attempt < maxAttempts)
            {
                var delay = TimeSpan.FromMilliseconds(200 * attempt);
                _logger.LogWarning(ex,
                    "Maxio request {Method} {Path} failed; retrying in {Delay} ms (attempt {Attempt}/{MaxAttempts}).",
                    method, relativePath, delay.TotalMilliseconds, attempt, maxAttempts);
                await Task.Delay(delay, cancellationToken);
            }
            finally
            {
                response?.Dispose();
            }
        }

        throw new MaxioApiException(HttpStatusCode.BadGateway, "Maxio billing API request failed after retries.");
    }

    private static bool IsRetryable(HttpStatusCode statusCode) =>
        statusCode == HttpStatusCode.TooManyRequests || statusCode == HttpStatusCode.ServiceUnavailable;

    private static TimeSpan GetRetryDelay(HttpResponseMessage response, int attempt)
    {
        if (response.Headers.RetryAfter?.Delta is { } delta && delta > TimeSpan.Zero)
        {
            return delta;
        }

        if (response.Headers.RetryAfter?.Date is { } date)
        {
            var untilDate = date - DateTimeOffset.UtcNow;
            if (untilDate > TimeSpan.Zero)
            {
                return untilDate;
            }
        }

        return TimeSpan.FromMilliseconds(250 * attempt);
    }

    private static T ParseEnvelope<T>(JsonElement root, string envelopeName)
    {
        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty(envelopeName, out var inner) &&
            inner.ValueKind == JsonValueKind.Object)
        {
            var value = inner.Deserialize<T>(SerializerOptions);
            if (value is not null)
            {
                return value;
            }
        }

        throw new MaxioApiException(
            HttpStatusCode.BadGateway,
            $"Unexpected Maxio response: missing '{envelopeName}' object.");
    }

    private static IReadOnlyList<T> ParseEnvelopeList<T>(JsonElement root, string envelopeName)
    {
        var results = new List<T>();
        var array = root;

        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("items", out var items))
        {
            array = items;
        }

        if (array.ValueKind != JsonValueKind.Array)
        {
            return results;
        }

        foreach (var element in array.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var candidate = element;
            if (element.TryGetProperty(envelopeName, out var inner) && inner.ValueKind == JsonValueKind.Object)
            {
                candidate = inner;
            }

            var value = candidate.Deserialize<T>(SerializerOptions);
            if (value is not null)
            {
                results.Add(value);
            }
        }

        return results;
    }

    private static string ExtractError(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return "Maxio billing API request failed.";
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("errors", out var errors))
            {
                var formatted = FormatErrorElement(errors);
                if (!string.IsNullOrWhiteSpace(formatted))
                {
                    return formatted;
                }
            }
        }
        catch (JsonException)
        {
        }

        return body.Length > 1000 ? body[..1000] : body;
    }

    private static string FormatErrorElement(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.String => element.GetString() ?? string.Empty,
            JsonValueKind.Array => string.Join("; ", element.EnumerateArray().Select(FormatErrorElement)),
            JsonValueKind.Object => string.Join("; ", element.EnumerateObject().Select(property => $"{property.Name}: {FormatErrorElement(property.Value)}")),
            _ => element.ToString()
        };
    }
}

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
    private const int MaxPageSize = 200;
    private const int MaxPages = 100;
    private const int MaxAttempts = 3;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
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

        if (_settings.HasApiKey)
        {
            var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_settings.ApiKey}:X"));
            _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        }

        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _httpClient.Timeout = TimeSpan.FromSeconds(60);

    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(string productFamilyHandle, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(productFamilyHandle))
        {
            throw new MaxioConfigurationException("Maxio product family handle is not configured. Set the Maxio:ProductFamilyHandle configuration value.");
        }

        var products = new List<MaxioProduct>();
        var escapedHandle = Uri.EscapeDataString(productFamilyHandle.Trim());

        for (var page = 1; page <= MaxPages; page++)
        {
            var path = $"product_families/handle:{escapedHandle}/products.json?page={page}&per_page={MaxPageSize}";
            var envelopes = await SendAsync<List<MaxioProductEnvelope>>(HttpMethod.Get, path, null, allowNotFound: false, cancellationToken)
                .ConfigureAwait(false);

            if (envelopes is null || envelopes.Count == 0)
            {
                break;
            }

            products.AddRange(envelopes.Select(e => e.Product).Where(p => p is not null));

            if (envelopes.Count < MaxPageSize)
            {
                break;
            }
        }

        return products;
    }

    public async Task<MaxioProduct?> ReadProductByHandleAsync(string productHandle, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(productHandle))
        {
            return null;
        }

        var path = $"products/handle/{Uri.EscapeDataString(productHandle.Trim())}.json";
        var response = await SendAsync<MaxioProductResponse>(HttpMethod.Get, path, null, allowNotFound: true, cancellationToken)
            .ConfigureAwait(false);
        return response?.Product;
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var response = await SendAsync<MaxioCustomerEnvelope>(HttpMethod.Get, path, null, allowNotFound: true, cancellationToken)
            .ConfigureAwait(false);
        return response?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(
        string firstName,
        string lastName,
        string email,
        string reference,
        CancellationToken cancellationToken)
    {
        var request = new MaxioCreateCustomerRequest
        {
            Customer = new MaxioCreateCustomer
            {
                FirstName = firstName,
                LastName = lastName,
                Email = email,
                Reference = reference
            }
        };

        var response = await SendAsync<MaxioCustomerEnvelope>(HttpMethod.Post, "customers.json", request, allowNotFound: false, cancellationToken)
            .ConfigureAwait(false);
        return response?.Customer ?? throw new MaxioApiException(500, "Maxio returned an empty customer response.");
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken)
    {
        var path = $"customers/{customerId}/subscriptions.json";
        var envelopes = await SendAsync<List<MaxioSubscriptionEnvelope>>(HttpMethod.Get, path, null, allowNotFound: false, cancellationToken)
            .ConfigureAwait(false);
        return envelopes?.Select(e => e.Subscription).Where(s => s is not null).ToList() ?? new List<MaxioSubscription>();
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(
        string productHandle,
        int customerId,
        string reference,
        string? paymentCollectionMethod,
        CancellationToken cancellationToken)
    {
        var request = new MaxioCreateSubscriptionRequest
        {
            Subscription = new MaxioCreateSubscription
            {
                ProductHandle = productHandle,
                CustomerId = customerId,
                Reference = reference,
                PaymentCollectionMethod = paymentCollectionMethod
            }
        };

        var response = await SendAsync<MaxioSubscriptionEnvelope>(HttpMethod.Post, "subscriptions.json", request, allowNotFound: false, cancellationToken)
            .ConfigureAwait(false);
        return response?.Subscription ?? throw new MaxioApiException(500, "Maxio returned an empty subscription response.");
    }

    private static Uri ResolveBaseUri(MaxioSettings settings)
    {
        if (settings.HasBaseUrl)
        {
            var configured = settings.BaseUrl!.Trim();
            if (!configured.EndsWith('/'))
            {
                configured += "/";
            }

            if (!Uri.TryCreate(configured, UriKind.Absolute, out var overrideUri))
            {
                throw new MaxioConfigurationException("Maxio:BaseUrl is not a valid absolute URL.");
            }

            return overrideUri;
        }

        if (!settings.HasSubdomain)
        {
            throw new MaxioConfigurationException("Maxio subdomain is not configured. Set Maxio:Subdomain or Maxio:BaseUrl.");
        }

        var subdomain = settings.Subdomain.Trim();
        if (!Uri.TryCreate($"https://{subdomain}.chargify.com/", UriKind.Absolute, out var derivedUri))
        {
            throw new MaxioConfigurationException("Maxio:Subdomain does not produce a valid API URL.");
        }

        return derivedUri;
    }

    private Uri EnsureConfigured()
    {
        if (!_settings.HasApiKey)
        {
            throw new MaxioConfigurationException("Maxio API key is not configured. Set the Maxio:ApiKey configuration value.");
        }

        return ResolveBaseUri(_settings);
    }

    private async Task<T?> SendAsync<T>(
        HttpMethod method,
        string relativePath,
        object? body,
        bool allowNotFound,
        CancellationToken cancellationToken)
    {
        var baseUri = EnsureConfigured();
        var bodyJson = body is null ? null : JsonSerializer.Serialize(body, JsonOptions);
        var requestUri = new Uri(baseUri, relativePath);

        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            using var request = new HttpRequestMessage(method, requestUri);
            if (bodyJson is not null)
            {
                request.Content = new StringContent(bodyJson, Encoding.UTF8, "application/json");
            }

            HttpResponseMessage response;
            try
            {
                response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (attempt < MaxAttempts && method == HttpMethod.Get)
            {
                _logger.LogWarning(ex, "Transient Maxio request failure for {Method} {Path}; attempt {Attempt}.", method, relativePath, attempt);
                await DelayBeforeRetryAsync(null, attempt, cancellationToken).ConfigureAwait(false);
                continue;
            }

            using (response)
            {
                var statusCode = (int)response.StatusCode;

                if (response.IsSuccessStatusCode)
                {
                    if (response.StatusCode == HttpStatusCode.NoContent || response.Content.Headers.ContentLength == 0)
                    {
                        return default;
                    }

                    var responseBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(responseBody))
                    {
                        return default;
                    }

                    return JsonSerializer.Deserialize<T>(responseBody, JsonOptions);
                }

                if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
                {
                    return default;
                }

                var errorBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                var retryable = response.StatusCode == HttpStatusCode.TooManyRequests
                    || (method == HttpMethod.Get && statusCode >= 500 && statusCode < 600);

                if (retryable && attempt < MaxAttempts)
                {
                    _logger.LogWarning(
                        "Maxio returned {StatusCode} for {Method} {Path}; attempt {Attempt}. Retrying.",
                        statusCode,
                        method,
                        relativePath,
                        attempt);
                    await DelayBeforeRetryAsync(response, attempt, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                throw CreateApiException(statusCode, errorBody);
            }
        }

        throw new MaxioApiException(503, "Maxio request failed after retries.");
    }

    private static async Task DelayBeforeRetryAsync(HttpResponseMessage? response, int attempt, CancellationToken cancellationToken)
    {
        var delay = TimeSpan.FromSeconds(Math.Min(8, attempt));
        var retryAfter = response?.Headers.RetryAfter;
        if (retryAfter is not null)
        {
            if (retryAfter.Delta.HasValue)
            {
                delay = retryAfter.Delta.Value;
            }
            else if (retryAfter.Date.HasValue)
            {
                delay = retryAfter.Date.Value - DateTimeOffset.UtcNow;
            }
        }

        if (delay < TimeSpan.Zero)
        {
            delay = TimeSpan.Zero;
        }

        if (delay > TimeSpan.FromSeconds(10))
        {
            delay = TimeSpan.FromSeconds(10);
        }

        await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
    }

    private static MaxioApiException CreateApiException(int statusCode, string errorBody)
    {
        var errors = ExtractErrors(errorBody);
        var message = errors.Count > 0
            ? string.Join("; ", errors)
            : $"Maxio API request failed with status code {statusCode}.";

        return new MaxioApiException(statusCode, message, errors);
    }

    private static IReadOnlyList<string> ExtractErrors(string errorBody)
    {
        if (string.IsNullOrWhiteSpace(errorBody))
        {
            return Array.Empty<string>();
        }

        try
        {
            using var document = JsonDocument.Parse(errorBody);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("errors", out var errorsElement))
            {
                if (errorsElement.ValueKind == JsonValueKind.Array)
                {
                    return errorsElement.EnumerateArray()
                        .Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() : e.ToString())
                        .Where(s => !string.IsNullOrWhiteSpace(s))
                        .Select(s => s!)
                        .ToList();
                }

                if (errorsElement.ValueKind == JsonValueKind.Object)
                {
                    var messages = new List<string>();
                    foreach (var property in errorsElement.EnumerateObject())
                    {
                        var value = property.Value.ValueKind == JsonValueKind.String
                            ? property.Value.GetString()
                            : property.Value.ToString();
                        if (!string.IsNullOrWhiteSpace(value))
                        {
                            messages.Add($"{property.Name}: {value}");
                        }
                    }

                    return messages;
                }

                if (errorsElement.ValueKind == JsonValueKind.String)
                {
                    var value = errorsElement.GetString();
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        return new[] { value };
                    }
                }
            }
        }
        catch (JsonException)
        {
        }

        return new[] { errorBody.Length > 500 ? errorBody[..500] : errorBody };
    }
}

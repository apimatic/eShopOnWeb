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
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Maxio;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Services.Maxio;

/// <summary>
/// Hand-written client for the Maxio Advanced Billing API, built strictly against the
/// OpenAPI specification in maxio-spec/maxio/openapi.yaml:
///  - Authentication: HTTP Basic, username = API key, password = "x" (spec securitySchemes.BasicAuth).
///  - Base URL: from the spec's server template, or the Maxio:BaseUrl override.
///  - Operations: List Products for Product Family, Read Customer by Reference, Create Customer,
///    List Customer Subscriptions, Create Subscription.
/// Transient failures (network errors, 408, 429, 5xx) are retried with exponential backoff.
/// </summary>
public class MaxioBillingClient : IMaxioBillingClient
{
    private const int MaxAttempts = 3;
    private static readonly TimeSpan BaseRetryDelay = TimeSpan.FromMilliseconds(400);
    private const int MaxLoggedBodyLength = 2000;

    // The wire format is snake_case per the specification; models are PascalCase.
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly IAppLogger<MaxioBillingClient> _logger;
    private readonly string _authorizationValue;

    public MaxioBillingClient(HttpClient httpClient, IOptions<MaxioOptions> options, IAppLogger<MaxioBillingClient> logger)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        var maxioOptions = options?.Value ?? throw new ArgumentNullException(nameof(options));
        if (string.IsNullOrWhiteSpace(maxioOptions.ApiKey))
        {
            throw new MaxioConfigurationException(
                $"Maxio:{nameof(MaxioOptions.ApiKey)} must be configured (see MAXIO_API_KEY / user-secrets).");
        }

        _httpClient.BaseAddress = new Uri(maxioOptions.ResolveBaseUrl());
        _httpClient.DefaultRequestHeaders.Accept.ParseAdd("application/json");

        // Spec: "The username is a Maxio Chargify API key. The password is x."
        _authorizationValue = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{maxioOptions.ApiKey}:x"));
    }

    public async Task<IReadOnlyList<MaxioProduct>> GetProductFamilyProductsAsync(string productFamilyHandle, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(productFamilyHandle))
        {
            throw new ArgumentException("Product family handle is required.", nameof(productFamilyHandle));
        }

        // Path parameter accepts "either the product family's id or its handle prefixed with `handle:`".
        var path = $"/product_families/handle:{Uri.EscapeDataString(productFamilyHandle)}/products.json";
        var response = await SendAsync<List<MaxioProductResponse>>(HttpMethod.Get, path, body: null, cancellationToken);

        var products = response?
            .Where(r => r.Product is not null)
            .Select(r => r.Product!)
            .ToList() ?? new List<MaxioProduct>();

        return products;
    }

    public async Task<MaxioCustomer?> GetCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(reference))
        {
            throw new ArgumentException("Customer reference is required.", nameof(reference));
        }

        var path = $"/customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var response = await SendAsync<MaxioCustomerResponse>(HttpMethod.Get, path, body: null, cancellationToken, notFoundMeansNull: true);

        return response?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomerRequest request, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync<MaxioCustomerResponse>(HttpMethod.Post, "/customers.json", request, cancellationToken);

        return response?.Customer
            ?? throw new InvalidOperationException("Maxio returned an unexpected response while creating a customer.");
    }

    public async Task<IReadOnlyList<MaxioSubscription>> GetCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        var path = $"/customers/{customerId}/subscriptions.json";
        var response = await SendAsync<List<MaxioSubscriptionResponse>>(HttpMethod.Get, path, body: null, cancellationToken);

        return response?
            .Where(r => r.Subscription is not null)
            .Select(r => r.Subscription!)
            .ToList() ?? new List<MaxioSubscription>();
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscriptionRequest request, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Post, "/subscriptions.json", request, cancellationToken);

        return response?.Subscription
            ?? throw new InvalidOperationException("Maxio returned an unexpected response while creating a subscription.");
    }

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken cancellationToken, bool notFoundMeansNull = false)
    {
        var json = body is null ? null : JsonSerializer.Serialize(body, body.GetType(), JsonOptions);
        var attempt = 0;

        while (true)
        {
            attempt++;
            HttpResponseMessage? response = null;
            try
            {
                using var request = new HttpRequestMessage(method, path);
                request.Headers.TryAddWithoutValidation("Authorization", $"Basic {_authorizationValue}");
                if (json is not null)
                {
                    request.Content = new StringContent(json, Encoding.UTF8, "application/json");
                }

                response = await _httpClient.SendAsync(request, cancellationToken);

                if (IsRetryable((int)response.StatusCode) && attempt < MaxAttempts)
                {
                    _logger.LogWarning("Maxio API returned {StatusCode} for {Method} {Path}; retry {Attempt}/{MaxAttempts}.",
                        (int)response.StatusCode, method, path, attempt, MaxAttempts);
                    response.Dispose();
                    await Task.Delay(GetRetryDelay(attempt), cancellationToken);
                    continue;
                }

                var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

                if (notFoundMeansNull && response.StatusCode == HttpStatusCode.NotFound)
                {
                    return default;
                }

                if (!response.IsSuccessStatusCode)
                {
                    throw new MaxioApiException((int)response.StatusCode, ParseErrors(responseBody), responseBody);
                }

                if (string.IsNullOrWhiteSpace(responseBody))
                {
                    return default;
                }

                return JsonSerializer.Deserialize<T>(responseBody, JsonOptions);
            }
            catch (HttpRequestException ex) when (attempt < MaxAttempts && !cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning("Maxio API request to {Method} {Path} failed transiently ({Message}); retry {Attempt}/{MaxAttempts}.",
                    method, path, ex.Message, attempt, MaxAttempts);
                await Task.Delay(GetRetryDelay(attempt), cancellationToken);
            }
            finally
            {
                response?.Dispose();
            }
        }
    }

    private static bool IsRetryable(int statusCode) =>
        statusCode == 408 || statusCode == 429 || (statusCode >= 500 && statusCode <= 599);

    private static TimeSpan GetRetryDelay(int attempt) =>
        TimeSpan.FromMilliseconds(BaseRetryDelay.TotalMilliseconds * Math.Pow(2, attempt - 1));

    /// <summary>
    /// Extracts human-readable messages from a Maxio error body. The specification models
    /// errors as { "errors": ... }, which can be a list of messages, a map of field => message,
    /// or a plain string; anything else falls back to the raw (truncated) body.
    /// </summary>
    private static IReadOnlyList<string> ParseErrors(string responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return Array.Empty<string>();
        }

        try
        {
            using var document = JsonDocument.Parse(responseBody);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("errors", out var errors))
            {
                switch (errors.ValueKind)
                {
                    case JsonValueKind.Array:
                        return errors.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String
                            ? e.GetString()!
                            : e.GetRawText()).ToList();
                    case JsonValueKind.Object:
                        return errors.EnumerateObject()
                            .Select(p => $"{p.Name}: {(p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : p.Value.GetRawText())}")
                            .ToList();
                    case JsonValueKind.String:
                        return new[] { errors.GetString()! };
                }
            }
        }
        catch (JsonException)
        {
            // Fall through to the raw body below.
        }

        return new[]
        {
            responseBody.Length > MaxLoggedBodyLength
                ? responseBody.Substring(0, MaxLoggedBodyLength) + "..."
                : responseBody
        };
    }
}
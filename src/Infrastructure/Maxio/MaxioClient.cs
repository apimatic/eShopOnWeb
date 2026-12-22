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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// HTTP transport for the Maxio Advanced Billing API.
/// <para>
/// Contract (verified against the official Maxio developer documentation and a live sandbox):
/// base address https://{subdomain}.chargify.com, HTTP Basic authentication using the site API
/// key as the username and "X" as the password, <c>.json</c> resource paths, and JSON bodies.
/// </para>
/// </summary>
public class MaxioClient : IMaxioClient
{
    public const string HttpClientName = "maxio";

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<MaxioClient> _logger;
    private readonly MaxioOptions _options;

    public MaxioClient(IHttpClientFactory httpClientFactory, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<IReadOnlyList<MaxioPlan>> GetPlansAsync(string productFamilyReference, CancellationToken cancellationToken = default)
    {
        var path = $"/product_families/{Uri.EscapeDataString(productFamilyReference)}/products.json";
        var json = await SendAsync(HttpMethod.Get, path, body: null, cancellationToken).ConfigureAwait(false);

        var products = Deserialize<List<ProductEnvelope>>(json) ?? new List<ProductEnvelope>();
        var plans = new List<MaxioPlan>(products.Count);
        foreach (var envelope in products)
        {
            if (envelope.Product is not null)
            {
                plans.Add(envelope.Product);
            }
        }

        return plans;
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var path = $"/customers/lookup.json?reference={Uri.EscapeDataString(reference)}";

        string json;
        try
        {
            json = await SendAsync(HttpMethod.Get, path, body: null, cancellationToken).ConfigureAwait(false);
        }
        catch (MaxioApiException ex) when (ex.IsNotFound)
        {
            // A missing customer is an expected outcome here, not a failure: the caller creates one.
            return null;
        }

        var envelope = Deserialize<CustomerEnvelope>(json);
        return envelope?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(CustomerDraft draft, string uniquenessToken, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(draft);

        var body = new
        {
            customer = new
            {
                reference = draft.Reference,
                email = draft.Email,
                first_name = draft.FirstName,
                last_name = draft.LastName,
            },
            uniqueness_token = uniquenessToken,
        };

        var json = await SendAsync(HttpMethod.Post, "/customers.json", body, cancellationToken).ConfigureAwait(false);

        var customer = Deserialize<CustomerEnvelope>(json)?.Customer
            ?? throw new MaxioApiException(HttpStatusCode.OK, HttpMethod.Post.Method, "/customers.json",
                new[] { "The response did not contain a customer." });

        return customer;
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        var path = $"/customers/{customerId}/subscriptions.json";
        var json = await SendAsync(HttpMethod.Get, path, body: null, cancellationToken).ConfigureAwait(false);

        var subscriptions = Deserialize<List<SubscriptionEnvelope>>(json) ?? new List<SubscriptionEnvelope>();
        var result = new List<MaxioSubscription>(subscriptions.Count);
        foreach (var envelope in subscriptions)
        {
            if (envelope.Subscription is not null)
            {
                result.Add(envelope.Subscription);
            }
        }

        return result;
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(SubscriptionDraft draft, string uniquenessToken, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(draft);

        var body = new
        {
            subscription = new
            {
                product_handle = draft.ProductHandle,
                customer_reference = draft.CustomerReference,
                reference = draft.Reference,
                payment_collection_method = draft.PaymentCollectionMethod,
            },
            uniqueness_token = uniquenessToken,
        };

        var json = await SendAsync(HttpMethod.Post, "/subscriptions.json", body, cancellationToken).ConfigureAwait(false);

        return Deserialize<SubscriptionEnvelope>(json)?.Subscription
            ?? throw new MaxioApiException(HttpStatusCode.Created, HttpMethod.Post.Method, "/subscriptions.json",
                new[] { "The response did not contain a subscription." });
    }

    /// <summary>
    /// Performs a request against the Maxio API, retrying transient failures. Retrying a
    /// data-changing request is safe because every such call carries a <c>uniqueness_token</c>.
    /// </summary>
    private async Task<string> SendAsync(HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        var client = _httpClientFactory.CreateClient(HttpClientName);
        var payload = body is null ? null : JsonSerializer.Serialize(body, SerializerOptions);

        const int maxAttempts = 3;
        for (var attempt = 1; ; attempt++)
        {
            HttpResponseMessage? response = null;
            try
            {
                using var request = new HttpRequestMessage(method, path);
                if (payload is not null)
                {
                    request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
                }

                response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
                var content = response.Content is null ? string.Empty : await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

                if (response.IsSuccessStatusCode)
                {
                    return content;
                }

                if (IsTransient(response.StatusCode) && attempt < maxAttempts)
                {
                    _logger.LogWarning(
                        "Maxio API {Method} {Path} returned {(int)StatusCode}; retrying ({Attempt}/{MaxAttempts}).",
                        method.Method, path, (int)response.StatusCode, attempt, maxAttempts);

                    await Task.Delay(RetryDelay(attempt), cancellationToken).ConfigureAwait(false);
                    continue;
                }

                throw new MaxioApiException(response.StatusCode, method.Method, path, ExtractErrors(content));
            }
            catch (HttpRequestException ex) when (attempt < maxAttempts)
            {
                _logger.LogWarning(ex, "Maxio API {Method} {Path} failed at the transport layer; retrying ({Attempt}/{MaxAttempts}).",
                    method.Method, path, attempt, maxAttempts);
                await Task.Delay(RetryDelay(attempt), cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                response?.Dispose();
            }
        }
    }

    private static bool IsTransient(HttpStatusCode statusCode) =>
        statusCode == HttpStatusCode.RequestTimeout ||
        (int)statusCode >= 500 ||
        statusCode == HttpStatusCode.TooManyRequests;

    private static TimeSpan RetryDelay(int attempt) => TimeSpan.FromMilliseconds(200 * Math.Pow(2, attempt - 1));

    /// <summary>Pulls Maxio's error messages out of its error envelope, if one is present.</summary>
    private static IReadOnlyList<string> ExtractErrors(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return Array.Empty<string>();
        }

        try
        {
            using var document = JsonDocument.Parse(content);
            var errors = new List<string>();

            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                CollectErrorMessages(document.RootElement, errors);
            }

            return errors.Count > 0 ? errors : new[] { Truncate(content) };
        }
        catch (JsonException)
        {
            // Maxio can answer with HTML (for example on a gateway error) — surface it truncated.
            return new[] { Truncate(content) };
        }
    }

    private static void CollectErrorMessages(JsonElement element, List<string> errors)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (!string.Equals(property.Name, "errors", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (property.Value.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in property.Value.EnumerateArray())
                {
                    errors.Add(item.ValueKind == JsonValueKind.String ? item.GetString()! : item.GetRawText());
                }
            }
            else if (property.Value.ValueKind == JsonValueKind.String)
            {
                errors.Add(property.Value.GetString()!);
            }
        }
    }

    private static string Truncate(string value) => value.Length <= 500 ? value : value.Substring(0, 500) + "...";

    private static T? Deserialize<T>(string json) where T : class =>
        string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<T>(json, SerializerOptions);

    private sealed class ProductEnvelope
    {
        [JsonPropertyName("product")]
        public MaxioPlan? Product { get; set; }
    }

    private sealed class CustomerEnvelope
    {
        [JsonPropertyName("customer")]
        public MaxioCustomer? Customer { get; set; }
    }

    private sealed class SubscriptionEnvelope
    {
        [JsonPropertyName("subscription")]
        public MaxioSubscription? Subscription { get; set; }
    }
}
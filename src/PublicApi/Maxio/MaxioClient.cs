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

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Thin, typed HTTP client for the Maxio (Advanced Billing) REST API.
/// <para>
/// Authentication is HTTP Basic with the site API key as the username and "X" as the password, per the
/// official contract (developers.maxio.com). All endpoints use the ".json" format suffix.
/// </para>
/// <para>
/// This client only transports: it deserializes responses, maps error payloads to <see cref="MaxioApiException"/>
/// and encodes Maxio's documented special cases (404 on customer lookup by reference, 409 on
/// uniqueness-token duplicate prevention). Business orchestration (idempotency, defaults) lives in
/// <see cref="MaxioBillingService"/>.
/// </para>
/// </summary>
public class MaxioClient
{
    private const int MaxPageSize = 200;
    private const int MaxPages = 100; // safety valve for the pagination loop

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.Never
    };

    private readonly HttpClient _http;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioClient> _logger;

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        _http = http;
        _options = options.Value;
        _logger = logger;

        if (!string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            // Maxio API auth: Basic Auth, API key as username, "X" as password.
            var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_options.ApiKey}:X"));
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        }

        _http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
    }

    /// <summary>Throws a descriptive <see cref="MaxioConfigurationException"/> when the client cannot be used.</summary>
    public void EnsureConfigured()
    {
        if (!_options.IsConfigured)
        {
            throw new MaxioConfigurationException(
                "The Maxio subscription billing integration is not configured. Set " +
                $"{MaxioOptions.SectionName}:ApiKey and {MaxioOptions.SectionName}:Subdomain (or {MaxioOptions.SectionName}:BaseUrl) " +
                "via user-secrets or environment variables.");
        }
    }

    /// <summary>
    /// Lists the (non-archived and archived) products of a product family, identified by numeric id or by
    /// "handle:{handle}". GET /product_families/{id-or-handle}/products.json — paginated.
    /// </summary>
    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(string productFamilyIdOrHandle, CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var results = new List<MaxioProduct>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var path = $"product_families/{Uri.EscapeDataString(productFamilyIdOrHandle)}/products.json?page={page}&per_page={MaxPageSize}";
            var json = await SendAsync(HttpMethod.Get, path, body: null, cancellationToken);
            var envelope = JsonSerializer.Deserialize<List<MaxioProductEnvelope>>(json, JsonOptions) ?? new List<MaxioProductEnvelope>();
            foreach (var item in envelope)
            {
                if (item.Product is not null)
                {
                    results.Add(item.Product);
                }
            }

            if (envelope.Count < MaxPageSize)
            {
                break;
            }
        }

        return results;
    }

    /// <summary>
    /// Finds a customer by their unique reference value. GET /customers/lookup.json?reference={reference}.
    /// Returns null when no customer with that reference exists (Maxio answers 404).
    /// </summary>
    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        try
        {
            var json = await SendCoreAsync(request, cancellationToken);
            var envelope = JsonSerializer.Deserialize<MaxioCustomerEnvelope>(json, JsonOptions);
            return envelope?.Customer;
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <summary>
    /// Creates a customer. POST /customers.json. The reference value must be unique across the site;
    /// a duplicate reference comes back as 422 (see <see cref="MaxioApiException"/>).
    /// </summary>
    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerRequest customer, CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var body = JsonSerializer.Serialize(new { customer }, JsonOptions);
        var json = await SendAsync(HttpMethod.Post, "customers.json", body, cancellationToken);
        var envelope = JsonSerializer.Deserialize<MaxioCustomerEnvelope>(json, JsonOptions);
        if (envelope?.Customer is null)
        {
            throw new MaxioApiException(HttpStatusCode.BadGateway, new[] { "Maxio returned an unexpected customer payload." });
        }

        return envelope.Customer;
    }

    /// <summary>
    /// Creates a subscription for an existing customer (identified by reference) on a product (plan).
    /// POST /subscriptions.json with a top-level uniqueness_token for duplicate prevention.
    /// <para>
    /// A repeated token is rejected by Maxio with 409 Conflict
    /// ({"errors":["DuplicatePrevention::DuplicateSubmissionError"]}) — surfaced as
    /// <see cref="MaxioApiException"/> with StatusCode 409 so callers can recover by reading the
    /// customer's subscriptions back.
    /// </para>
    /// </summary>
    public async Task<MaxioSubscription> CreateSubscriptionAsync(
        string productHandle,
        string customerReference,
        string uniquenessToken,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var payload = new MaxioSubscriptionRequest
        {
            Subscription = new MaxioSubscriptionBody
            {
                ProductHandle = productHandle,
                CustomerReference = customerReference,
                PaymentCollectionMethod = _options.PaymentCollectionMethod
            },
            UniquenessToken = uniquenessToken
        };
        var body = JsonSerializer.Serialize(payload, JsonOptions);
        var json = await SendAsync(HttpMethod.Post, "subscriptions.json", body, cancellationToken);
        var envelope = JsonSerializer.Deserialize<MaxioSubscriptionEnvelope>(json, JsonOptions);
        if (envelope?.Subscription is null)
        {
            throw new MaxioApiException(HttpStatusCode.BadGateway, new[] { "Maxio returned an unexpected subscription payload." });
        }

        return envelope.Subscription;
    }

    /// <summary>
    /// Lists all subscriptions belonging to a customer. GET /customers/{customer_id}/subscriptions.json.
    /// </summary>
    public async Task<IReadOnlyList<MaxioSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var path = $"customers/{customerId}/subscriptions.json?per_page={MaxPageSize}";
        var json = await SendAsync(HttpMethod.Get, path, body: null, cancellationToken);
        var envelope = JsonSerializer.Deserialize<List<MaxioSubscriptionEnvelope>>(json, JsonOptions) ?? new List<MaxioSubscriptionEnvelope>();
        return envelope.Where(e => e.Subscription is not null).Select(e => e.Subscription!).ToList();
    }

    private async Task<string> SendAsync(HttpMethod method, string path, string? body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        return await SendCoreAsync(request, cancellationToken);
    }

    private async Task<string> SendCoreAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var response = await _http.SendAsync(request, cancellationToken);
        var payload = await response.Content.ReadAsStringAsync(cancellationToken);

        if (response.IsSuccessStatusCode)
        {
            LogSuccess(request, (int)response.StatusCode);
            return payload;
        }

        var errors = ParseErrors(payload);
        _logger.LogWarning(
            "Maxio API {Method} {Path} failed with {StatusCode}: {Errors}",
            request.Method.Method, request.AbsolutePathAndQuery(), (int)response.StatusCode, string.Join("; ", errors));

        throw new MaxioApiException(response.StatusCode, errors, DetailFromPayload(payload));
    }

    private void LogSuccess(HttpRequestMessage request, int statusCode)
    {
        _logger.LogDebug("Maxio API {Method} {Path} -> {StatusCode}", request.Method.Method, request.AbsolutePathAndQuery(), statusCode);
    }

    /// <summary>
    /// Parses Maxio error payloads. The "errors" member has been observed as an array of strings, a single
    /// string, and (for nested validation errors) an object — handle all shapes defensively.
    /// </summary>
    private static IReadOnlyList<string> ParseErrors(string payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return Array.Empty<string>();
        }

        try
        {
            using var document = JsonDocument.Parse(payload);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("errors", out var errorsElement))
            {
                return Flatten(errorsElement);
            }
        }
        catch (JsonException)
        {
            // Non-JSON error body (e.g. an HTML error page); fall through to the raw payload.
        }

        return new[] { payload.Length > 500 ? payload[..500] : payload };
    }

    private static List<string> Flatten(JsonElement element)
    {
        var results = new List<string>();
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                results.Add(element.GetString() ?? string.Empty);
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    results.AddRange(Flatten(item));
                }

                break;
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    results.AddRange(Flatten(property.Value));
                }

                break;
            default:
                if (element.ValueKind != JsonValueKind.Null)
                {
                    results.Add(element.ToString());
                }

                break;
        }

        return results.Where(r => !string.IsNullOrWhiteSpace(r)).ToList();
    }

    private static string? DetailFromPayload(string payload)
    {
        // Only used as a fallback detail message; keep it short and never include credentials.
        return string.IsNullOrWhiteSpace(payload) ? null : (payload.Length > 300 ? payload[..300] : payload);
    }
}

internal static class HttpRequestMessageExtensions
{
    public static string? AbsolutePathAndQuery(this HttpRequestMessage request) =>
        request.RequestUri is null ? null : request.RequestUri.PathAndQuery;
}
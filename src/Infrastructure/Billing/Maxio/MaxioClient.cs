using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// HTTP client for the Maxio Billing API.
///
/// Conventions (per Maxio Billing API documentation):
/// - Authentication: HTTP Basic with the API key as the username and "X" as the password.
/// - All endpoints take/return JSON ("*.json" paths); responses are wrapped in a single
///   root key (e.g. {"customer": {...}}), list endpoints return a top-level array of
///   wrapped items (e.g. [{"subscription": {...}}]).
/// - Errors arrive as {"errors": [...] | {...}} with a meaningful HTTP status.
/// - POST/PUT accept a top-level uniqueness_token for duplicate prevention; a repeated
///   token within 60 minutes is rejected with 409 Conflict.
/// - Transient failures (429, 5xx, network) are retried a bounded number of times with
///   backoff; the operations used here are idempotent, so retries are safe.
/// </summary>
public sealed class MaxioClient : IMaxioBillingApi
{
    private const int MaxAttempts = 3;
    private static readonly TimeSpan[] RetryDelays = { TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2) };
    private static readonly HashSet<int> TransientStatusCodes =
        new() { (int)HttpStatusCode.TooManyRequests, 500, 502, 503, 504 };
    private const int MaxPerPage = 200;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly HttpClient _http;

    public MaxioClient(HttpClient http)
    {
        _http = http;
    }

    public async Task<MaxioCustomer?> LookupCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var uri = BuildUri($"/customers/lookup.json?reference={Uri.EscapeDataString(reference)}");

        using var response = await SendAsync(() => _http.GetAsync(uri, cancellationToken), cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        var envelope = await ReadAndValidateAsync<MaxioCustomerEnvelope>(response, cancellationToken);
        return envelope?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerCreateRequest request, CancellationToken cancellationToken = default)
    {
        var customer = new Dictionary<string, object?>
        {
            ["first_name"] = request.FirstName,
            ["last_name"] = request.LastName,
            ["email"] = request.Email,
        };
        if (!string.IsNullOrWhiteSpace(request.Reference))
        {
            customer["reference"] = request.Reference;
        }
        if (!string.IsNullOrWhiteSpace(request.Organization))
        {
            customer["organization"] = request.Organization;
        }

        var payload = new Dictionary<string, object?> { ["customer"] = customer };

        using var response = await SendAsync(
            () => _http.PostAsync(BuildUri("/customers.json"), ToJsonContent(payload), cancellationToken),
            cancellationToken);

        var envelope = await ReadAndValidateAsync<MaxioCustomerEnvelope>(response, cancellationToken);
        return envelope?.Customer ?? throw new MaxioApiException(
            (int)response.StatusCode, Array.Empty<string>(), "Maxio API returned no customer for the create request.");
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken = default)
    {
        var uri = BuildUri($"/customers/{customerId}/subscriptions.json?per_page={MaxPerPage}");

        using var response = await SendAsync(() => _http.GetAsync(uri, cancellationToken), cancellationToken);
        var envelopes = await ReadAndValidateAsync<List<MaxioSubscriptionEnvelope>>(response, cancellationToken);

        return envelopes?
            .Where(e => e?.Subscription is not null)
            .Select(e => e.Subscription!)
            .ToList() ?? new List<MaxioSubscription>();
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioSubscriptionCreateRequest request, string? uniquenessToken, CancellationToken cancellationToken = default)
    {
        var subscription = new Dictionary<string, object?>
        {
            ["customer_id"] = request.CustomerId,
            ["product_handle"] = request.ProductHandle,
        };

        if (!string.IsNullOrWhiteSpace(request.PaymentCollectionMethod))
        {
            subscription["payment_collection_method"] = request.PaymentCollectionMethod;
        }

        var payload = new Dictionary<string, object?> { ["subscription"] = subscription };
        if (!string.IsNullOrWhiteSpace(uniquenessToken))
        {
            payload["uniqueness_token"] = uniquenessToken;
        }

        using var response = await SendAsync(
            () => _http.PostAsync(BuildUri("/subscriptions.json"), ToJsonContent(payload), cancellationToken),
            cancellationToken);

        var envelope = await ReadAndValidateAsync<MaxioSubscriptionEnvelope>(response, cancellationToken);
        return envelope?.Subscription ?? throw new MaxioApiException(
            (int)response.StatusCode, Array.Empty<string>(), "Maxio API returned no subscription for the create request.");
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsForFamilyAsync(string productFamilyHandle, CancellationToken cancellationToken = default)
    {
        var uri = BuildUri($"/product_families/handle:{Uri.EscapeDataString(productFamilyHandle)}/products.json?per_page={MaxPerPage}");

        using var response = await SendAsync(() => _http.GetAsync(uri, cancellationToken), cancellationToken);
        var envelopes = await ReadAndValidateAsync<List<MaxioProductEnvelope>>(response, cancellationToken);

        return envelopes?
            .Where(e => e?.Product is not null)
            .Select(e => e.Product!)
            .ToList() ?? new List<MaxioProduct>();
    }

    /// <summary>
    /// Composes a request URI against the client's base address. Unlike HttpClient's
    /// root-relative combining, this preserves any path prefix carried by the base address
    /// (e.g. a Maxio:BaseUrl override pointing at an API gateway with a base path).
    /// </summary>
    private Uri BuildUri(string pathAndQuery)
    {
        if (_http.BaseAddress is null)
        {
            throw new InvalidOperationException("MaxioClient requires an HttpClient with a BaseAddress configured.");
        }

        var basePath = _http.BaseAddress.GetLeftPart(UriPartial.Path).TrimEnd('/');
        return new Uri($"{basePath}/{pathAndQuery.TrimStart('/')}");
    }

    /// <summary>
    /// Sends a request, retrying transient failures (network errors, timeouts, 429/5xx)
    /// with bounded backoff. Returns the successful (non-transient) response; the caller
    /// owns disposal.
    /// </summary>
    private static async Task<HttpResponseMessage> SendAsync(Func<Task<HttpResponseMessage>> send, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            HttpResponseMessage? response = null;
            try
            {
                response = await send();
            }
            catch (Exception ex) when (attempt < MaxAttempts && IsTransientException(ex) && !cancellationToken.IsCancellationRequested)
            {
                response?.Dispose();
                await Task.Delay(RetryDelays[attempt - 1], cancellationToken);
                continue;
            }

            if (attempt < MaxAttempts && TransientStatusCodes.Contains((int)response.StatusCode))
            {
                response.Dispose();
                await Task.Delay(RetryDelays[attempt - 1], cancellationToken);
                continue;
            }

            return response;
        }
    }

    private static bool IsTransientException(Exception ex) =>
        ex is HttpRequestException or TaskCanceledException;

    // Request payloads are dictionaries with literal Maxio attribute names, so they
    // serialize with the default options (no naming policy rewrite).
    private static StringContent ToJsonContent(object payload) =>
        new(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

    private static async Task<T?> ReadAndValidateAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var body = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            var errors = ParseErrors(body);
            var message = errors.Count > 0
                ? $"Maxio API request failed with status {(int)response.StatusCode}: {string.Join("; ", errors)}"
                : $"Maxio API request failed with status {(int)response.StatusCode}.";

            if (response.StatusCode == HttpStatusCode.Conflict)
            {
                throw new MaxioDuplicateSubmissionException(errors, message);
            }

            throw new MaxioApiException((int)response.StatusCode, errors, message);
        }

        if (string.IsNullOrWhiteSpace(body))
        {
            return default;
        }

        return JsonSerializer.Deserialize<T>(body, SerializerOptions);
    }

    /// <summary>
    /// Extracts messages from a Maxio error body: {"errors": ["..."]} or {"errors": {"field": "..."}}.
    /// </summary>
    private static IReadOnlyList<string> ParseErrors(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return Array.Empty<string>();
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("errors", out var errors) &&
                errors.ValueKind is JsonValueKind.Array or JsonValueKind.Object)
            {
                if (errors.ValueKind == JsonValueKind.Array)
                {
                    return errors.EnumerateArray()
                        .Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() ?? string.Empty : e.GetRawText())
                        .Where(e => e.Length > 0)
                        .ToList();
                }

                return errors.EnumerateObject()
                    .Select(p => p.Value.ValueKind == JsonValueKind.String
                        ? $"{p.Name}: {p.Value.GetString()}"
                        : $"{p.Name}: {p.Value.GetRawText()}")
                    .ToList();
            }
        }
        catch (JsonException)
        {
            // Fall through to the raw-body message below.
        }

        var truncated = body.Length > 500 ? body.Substring(0, 500) : body;
        return new[] { truncated };
    }

    private class MaxioCustomerEnvelope
    {
        public MaxioCustomer? Customer { get; set; }
    }

    private class MaxioSubscriptionEnvelope
    {
        public MaxioSubscription? Subscription { get; set; }
    }

    private class MaxioProductEnvelope
    {
        public MaxioProduct? Product { get; set; }
    }
}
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
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// HttpClient-based implementation of <see cref="IMaxioClient"/> built strictly
/// against the Maxio Advanced Billing OpenAPI specification (maxio-spec/):
///  - Authentication: HTTP Basic with the API key as username and "x" as password
///    (securitySchemes.BasicAuth in the spec).
///  - Base URL: Maxio:BaseUrl verbatim when set, otherwise
///    https://{Subdomain}.chargify.com (the spec's default production server).
///  - All request/response shapes follow the spec's schemas; error bodies follow
///    the spec's error models ("errors" as a list, a map, or a string).
/// </summary>
public class MaxioClient : IMaxioClient
{
    /// <summary>Name used to register/resolve the underlying IHttpClientFactory client.</summary>
    public const string HttpClientName = "maxio";

    /// <summary>The literal password required by the Maxio Basic authentication scheme.</summary>
    private const string BasicAuthPassword = "x";

    private const int MaxLoggedBodyLength = 512;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _http;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioClient> _logger;

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;

        // Configure lazily-tolerantly: a missing configuration must not crash the
        // host at startup; operations surface a clear error via EnsureConfigured().
        try
        {
            var baseUri = _options.ResolveBaseUrl();
            _http.BaseAddress = baseUri.AbsoluteUri.EndsWith('/')
                ? baseUri
                : new Uri(baseUri.AbsoluteUri + "/");
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogDebug(ex, "Maxio base URL is not configured yet; subscription operations will report a configuration error.");
        }

        if (!string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_options.ApiKey}:{BasicAuthPassword}"));
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(int page, int perPage, CancellationToken cancellationToken = default)
    {
        const string operation = "listProducts";
        EnsureConfigured(operation);

        using var response = await _http.GetAsync($"products.json?page={page}&per_page={perPage}", cancellationToken);
        await EnsureSuccessAsync(response, operation, cancellationToken);

        var envelopes = await ReadJsonAsync<List<ProductEnvelope>>(response, operation, cancellationToken);
        return envelopes?
            .Where(envelope => envelope.Product is not null)
            .Select(envelope => envelope.Product!)
            .ToList() ?? new List<MaxioProduct>();
    }

    /// <inheritdoc />
    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        const string operation = "readCustomerByReference";
        EnsureConfigured(operation);

        if (string.IsNullOrWhiteSpace(reference))
        {
            throw new ArgumentException("A customer reference is required.", nameof(reference));
        }

        var url = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        using var response = await _http.GetAsync(url, cancellationToken);

        // The spec documents only a 200 for this endpoint; a missing reference
        // is reported by the API as 404, which this integration maps to null.
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, operation, cancellationToken);

        var envelope = await ReadJsonAsync<CustomerEnvelope>(response, operation, cancellationToken);
        return envelope?.Customer;
    }

    /// <inheritdoc />
    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomerRequest request, CancellationToken cancellationToken = default)
    {
        const string operation = "createCustomer";
        EnsureConfigured(operation);

        using var response = await _http.PostAsJsonAsync("customers.json", request, JsonOptions, cancellationToken);
        await EnsureSuccessAsync(response, operation, cancellationToken);

        var envelope = await ReadJsonAsync<CustomerEnvelope>(response, operation, cancellationToken);
        if (envelope?.Customer is null)
        {
            throw new MaxioApiException(response.StatusCode, operation, "Maxio API returned no customer for the create request.");
        }

        return envelope.Customer;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        const string operation = "listCustomerSubscriptions";
        EnsureConfigured(operation);

        using var response = await _http.GetAsync($"customers/{customerId}/subscriptions.json", cancellationToken);
        await EnsureSuccessAsync(response, operation, cancellationToken);

        var envelopes = await ReadJsonAsync<List<SubscriptionEnvelope>>(response, operation, cancellationToken);
        return envelopes?
            .Where(envelope => envelope.Subscription is not null)
            .Select(envelope => envelope.Subscription!)
            .ToList() ?? new List<MaxioSubscription>();
    }

    /// <inheritdoc />
    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscriptionRequest request, CancellationToken cancellationToken = default)
    {
        const string operation = "createSubscription";
        EnsureConfigured(operation);

        using var response = await _http.PostAsJsonAsync("subscriptions.json", request, JsonOptions, cancellationToken);
        await EnsureSuccessAsync(response, operation, cancellationToken);

        var envelope = await ReadJsonAsync<SubscriptionEnvelope>(response, operation, cancellationToken);
        if (envelope?.Subscription is null)
        {
            throw new MaxioApiException(response.StatusCode, operation, "Maxio API returned no subscription for the create request.");
        }

        return envelope.Subscription;
    }

    private void EnsureConfigured(string operation)
    {
        try
        {
            _options.EnsureConfigured();
        }
        catch (InvalidOperationException ex)
        {
            // Surface configuration problems as a clear, actionable error rather
            // than an obscure downstream HTTP failure.
            throw new InvalidOperationException($"{ex.Message} (operation: {operation})", ex);
        }
    }

    private async Task EnsureSuccessAsync(HttpResponseMessage response, string operation, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            _logger.LogDebug("Maxio operation {Operation} completed with HTTP {StatusCode}.", operation, (int)response.StatusCode);
            return;
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        var errors = ParseErrors(body);

        _logger.LogWarning(
            "Maxio operation {Operation} failed with HTTP {StatusCode}. Errors: {Errors}",
            operation,
            (int)response.StatusCode,
            errors is { Count: > 0 } ? string.Join("; ", errors) : "(none)");

        throw new MaxioApiException(
            response.StatusCode,
            operation,
            errors,
            body.Length > MaxLoggedBodyLength ? body.Substring(0, MaxLoggedBodyLength) : body);
    }

    private static async Task<T?> ReadJsonAsync<T>(HttpResponseMessage response, string operation, CancellationToken cancellationToken) where T : class
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken);
        }
        catch (JsonException ex)
        {
            throw new MaxioApiException(
                response.StatusCode,
                operation,
                $"Maxio API returned an unexpected response body for '{operation}': {ex.Message}");
        }
    }

    /// <summary>
    /// Parses the spec's error models. The "errors" member may be a list of
    /// strings, a map of field name to message(s), or a plain string.
    /// </summary>
    internal static IReadOnlyList<string>? ParseErrors(string? body)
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
                return FlattenErrors(errors);
            }
        }
        catch (JsonException)
        {
            // Not JSON (e.g. an HTML error page); fall through.
        }

        return null;
    }

    private static List<string> FlattenErrors(JsonElement errors)
    {
        var result = new List<string>();

        switch (errors.ValueKind)
        {
            case JsonValueKind.String:
                var message = errors.GetString();
                if (!string.IsNullOrWhiteSpace(message))
                {
                    result.Add(message);
                }

                break;

            case JsonValueKind.Array:
                foreach (var item in errors.EnumerateArray())
                {
                    result.AddRange(FlattenErrors(item));
                }

                break;

            case JsonValueKind.Object:
                foreach (var property in errors.EnumerateObject())
                {
                    var flattened = FlattenErrors(property.Value);
                    result.AddRange(flattened.Select(message => $"{property.Name}: {message}"));
                }

                break;
        }

        return result;
    }

    // Response envelopes matching the spec's wrapped response schemas.

    private sealed class ProductEnvelope
    {
        public MaxioProduct? Product { get; set; }
    }

    private sealed class CustomerEnvelope
    {
        public MaxioCustomer? Customer { get; set; }
    }

    private sealed class SubscriptionEnvelope
    {
        public MaxioSubscription? Subscription { get; set; }
    }
}
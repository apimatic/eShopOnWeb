using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.eShopWeb.Infrastructure.Maxio.Models;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// HTTP client for the Maxio Advanced Billing endpoints used by eShopOnWeb, built strictly
/// against the authoritative OpenAPI spec in maxio-spec/. Request/response shapes follow the
/// spec's schemas (envelopes such as Customer-Response and Create-Subscription-Request are
/// modeled in <see cref="MaxioCustomerEnvelope"/> etc.); the auth scheme follows the spec's
/// securitySchemes.BasicAuth (configured on the HttpClient by <see cref="MaxioHttpClientSetup"/>).
/// </summary>
public class MaxioBillingClient : IMaxioBillingClient
{
    private const int HttpNotFound = 404;
    private const int MaxLoggedBodyLength = 500;

    // Maxio speaks snake_case JSON throughout (see the spec's schema examples). Nulls are
    // omitted on write so optional fields (e.g. subscription reference) are simply not sent.
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly ILogger<MaxioBillingClient> _logger;

    public MaxioBillingClient(HttpClient httpClient, ILogger<MaxioBillingClient> logger)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(string productFamilyHandle, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(productFamilyHandle))
        {
            throw new ArgumentException("A product family handle is required.", nameof(productFamilyHandle));
        }

        // GET /product_families/{product_family_id}/products.json
        // The path parameter accepts "the product family's id or its handle prefixed with handle:".
        var request = new HttpRequestMessage(HttpMethod.Get,
            $"product_families/handle:{Uri.EscapeDataString(productFamilyHandle)}/products.json");

        var response = await SendAsync<List<MaxioProductEnvelope>>(request, cancellationToken).ConfigureAwait(false);

        var products = new List<MaxioProduct>();
        if (response is not null)
        {
            foreach (var envelope in response)
            {
                if (envelope?.Product is not null)
                {
                    products.Add(envelope.Product);
                }
            }
        }

        return products;
    }

    /// <inheritdoc />
    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(reference))
        {
            throw new ArgumentException("A customer reference is required.", nameof(reference));
        }

        // GET /customers/lookup.json?reference={reference}
        var request = new HttpRequestMessage(HttpMethod.Get,
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}");

        try
        {
            var response = await SendAsync<MaxioCustomerEnvelope>(request, cancellationToken).ConfigureAwait(false);
            return response?.Customer;
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpNotFound)
        {
            // No customer carries this reference yet.
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<MaxioCustomer> CreateCustomerAsync(string firstName, string lastName, string email, string reference, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(firstName) || string.IsNullOrWhiteSpace(lastName) || string.IsNullOrWhiteSpace(email))
        {
            throw new ArgumentException("Maxio requires first_name, last_name and email to create a customer.");
        }

        if (string.IsNullOrWhiteSpace(reference))
        {
            throw new ArgumentException("A unique customer reference is required.", nameof(reference));
        }

        // POST /customers.json (Create-Customer-Request)
        var payload = new MaxioCustomerCreatePayload(firstName, lastName, email, reference);
        var request = new HttpRequestMessage(HttpMethod.Post, "customers.json") { Content = ToJsonContent(payload) };

        var response = await SendAsync<MaxioCustomerEnvelope>(request, cancellationToken).ConfigureAwait(false);

        return response?.Customer
            ?? throw new InvalidOperationException("Maxio returned a successful but empty response while creating a customer.");
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken = default)
    {
        // GET /customers/{customer_id}/subscriptions.json
        var request = new HttpRequestMessage(HttpMethod.Get, $"customers/{customerId}/subscriptions.json");

        var response = await SendAsync<List<MaxioSubscriptionEnvelope>>(request, cancellationToken).ConfigureAwait(false);

        var subscriptions = new List<MaxioSubscription>();
        if (response is not null)
        {
            foreach (var envelope in response)
            {
                if (envelope?.Subscription is not null)
                {
                    subscriptions.Add(envelope.Subscription);
                }
            }
        }

        return subscriptions;
    }

    /// <inheritdoc />
    public async Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(reference))
        {
            throw new ArgumentException("A subscription reference is required.", nameof(reference));
        }

        // GET /subscriptions/lookup.json?reference={reference} (documented 404 when not found)
        var request = new HttpRequestMessage(HttpMethod.Get,
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}");

        try
        {
            var response = await SendAsync<MaxioSubscriptionEnvelope>(request, cancellationToken).ConfigureAwait(false);
            return response?.Subscription;
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpNotFound)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<MaxioSubscription> CreateSubscriptionAsync(string productHandle, int customerId, string? reference, string? paymentCollectionMethod, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(productHandle))
        {
            throw new ArgumentException("A product handle is required to create a subscription.", nameof(productHandle));
        }

        // POST /subscriptions.json (Create-Subscription-Request)
        var payload = new MaxioSubscriptionCreatePayload(productHandle, customerId, reference, paymentCollectionMethod);
        var request = new HttpRequestMessage(HttpMethod.Post, "subscriptions.json") { Content = ToJsonContent(payload) };

        var response = await SendAsync<MaxioSubscriptionEnvelope>(request, cancellationToken).ConfigureAwait(false);

        return response?.Subscription
            ?? throw new InvalidOperationException("Maxio returned a successful but empty response while creating a subscription.");
    }

    /// <inheritdoc />
    public async Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken = default)
    {
        // GET /site.json — "Read Site"
        var request = new HttpRequestMessage(HttpMethod.Get, "site.json");

        var response = await SendAsync<MaxioSiteEnvelope>(request, cancellationToken).ConfigureAwait(false);

        return response?.Site
            ?? throw new InvalidOperationException("Maxio returned a successful but empty response while reading site data.");
    }

    private async Task<T?> SendAsync<T>(HttpRequestMessage request, CancellationToken cancellationToken) where T : class
    {
        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            var errors = ExtractErrors(body);
            _logger.LogWarning("Maxio API call {Method} {Path} failed with status {StatusCode}: {Body}",
                request.Method, request.RequestUri?.AbsolutePath, (int)response.StatusCode, Truncate(body));

            throw new MaxioApiException(
                (int)response.StatusCode,
                $"The Maxio API call {request.Method} {request.RequestUri?.AbsolutePath} failed with status code {(int)response.StatusCode}.",
                errors);
        }

        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(body, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(
                $"Failed to deserialize the Maxio API response for {request.RequestUri?.AbsolutePath}.", ex);
        }
    }

    private static StringContent ToJsonContent<T>(T payload)
    {
        return new StringContent(JsonSerializer.Serialize(payload, JsonOptions), Encoding.UTF8, "application/json");
    }

    /// <summary>
    /// Flattens the spec's error bodies into readable messages. The spec's error models allow
    /// { "errors": [ "msg", ... ] } (Error-List-Response) as well as attribute-keyed maps such
    /// as { "errors": { "customer": "msg" } } (Customer-Error-Response) or
    /// { "errors": { "attr": [ "msg", ... ] } }.
    /// </summary>
    private static IReadOnlyList<string> ExtractErrors(string body)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(body))
        {
            return errors;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("errors", out var errorsElement))
            {
                FlattenErrors(errorsElement, errors);
            }
        }
        catch (JsonException)
        {
            // Non-JSON error body (e.g. an HTML page from a proxy): nothing to extract.
        }

        return errors;
    }

    private static void FlattenErrors(JsonElement element, List<string> errors)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                var message = element.GetString();
                if (!string.IsNullOrWhiteSpace(message))
                {
                    errors.Add(message);
                }

                break;

            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    FlattenErrors(item, errors);
                }

                break;

            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    FlattenErrors(property.Value, errors);
                }

                break;
        }
    }

    private static string Truncate(string value)
    {
        return value.Length <= MaxLoggedBodyLength ? value : value.Substring(0, MaxLoggedBodyLength) + "...";
    }
}
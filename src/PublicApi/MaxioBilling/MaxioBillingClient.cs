using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.MaxioBilling;

/// <summary>
/// HTTP client for the Maxio Advanced Billing API subset used by eShopOnWeb.
/// Built strictly against the Maxio OpenAPI specification in <c>maxio-spec/</c>:
/// endpoints, query parameters, JSON envelopes, the HTTP Basic authentication scheme
/// (username = API key, password = "x") and the error model ({"errors": [...]}) all
/// come from that contract.
/// </summary>
public class MaxioBillingClient : IMaxioBillingClient
{
    /// <summary>
    /// The password half of the Maxio HTTP Basic credential, per the specification's
    /// BasicAuth security scheme ("The username is a Maxio Chargify API key. The password is x.").
    /// </summary>
    private const string BasicAuthPassword = "x";

    /// <summary>Maximum page size allowed by the specification (per_page).</summary>
    private const int MaxPerPage = 200;

    /// <summary>Safety cap on pagination loops (200 * 50 = 10,000 products per family).</summary>
    private const int MaxPages = 50;

    /// <summary>
    /// Collection method sent when creating subscriptions. eShopOnWeb never captures payment
    /// methods, and Maxio rejects automatic-collection signups whose balance cannot be charged
    /// ("No payment method was on file"). Remittance (invoice) collection is defined by the
    /// specification's Collection-Method schema and used in its own create-subscription examples.
    /// </summary>
    private const string RemittanceCollectionMethod = "remittance";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _httpClient;
    private readonly IOptions<MaxioOptions> _options;
    private readonly ILogger<MaxioBillingClient> _logger;

    public MaxioBillingClient(HttpClient httpClient, IOptions<MaxioOptions> options, ILogger<MaxioBillingClient> logger)
    {
        _httpClient = httpClient;
        _options = options;
        _logger = logger;

        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        // HTTP Basic authentication per the Maxio OpenAPI specification: the username is the
        // API key and the password is the literal "x". When no API key is configured the header
        // is omitted and the configuration guard below fails requests with a clear message.
        var apiKey = options.Value.ApiKey;
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{apiKey}:{BasicAuthPassword}"));
            _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MaxioProduct>> ListProductsForFamilyAsync(string productFamilyIdOrHandle, CancellationToken cancellationToken = default)
    {
        var baseUri = RequireApiBaseUri();
        var familySegment = Uri.EscapeDataString(productFamilyIdOrHandle);

        var products = new List<MaxioProduct>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var request = new HttpRequestMessage(HttpMethod.Get,
                new Uri(baseUri, $"product_families/{familySegment}/products.json?per_page={MaxPerPage}&page={page}"));

            using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
            await EnsureSuccessOrThrowAsync(response, $"listProductsForProductFamily (page {page})", cancellationToken).ConfigureAwait(false);

            var envelope = await ReadContentAsync<List<ProductEnvelope>>(response, "listProductsForProductFamily", cancellationToken).ConfigureAwait(false);
            var items = envelope
                .Where(e => e.Product is not null)
                .Select(e => e.Product!)
                .ToList();

            products.AddRange(items);

            if (items.Count < MaxPerPage)
            {
                return products;
            }

            if (page == MaxPages)
            {
                _logger.LogWarning(
                    "Stopped paginating Maxio products for product family '{Family}' after {MaxPages} pages; results may be incomplete.",
                    productFamilyIdOrHandle, MaxPages);
            }
        }

        return products;
    }

    /// <inheritdoc />
    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var baseUri = RequireApiBaseUri();
        var request = new HttpRequestMessage(HttpMethod.Get,
            new Uri(baseUri, $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}"));

        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);

        // The specification documents the 200 success shape for this operation; a reference
        // that matches no customer is answered with 404 (per the official Maxio documentation),
        // which the subscription flow treats as "customer does not exist yet".
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessOrThrowAsync(response, "readCustomerByReference", cancellationToken).ConfigureAwait(false);

        var envelope = await ReadContentAsync<CustomerEnvelope>(response, "readCustomerByReference", cancellationToken).ConfigureAwait(false);
        return envelope.Customer
            ?? throw new MaxioBillingException(
                "Maxio returned a customer lookup response without a customer object.",
                (int)response.StatusCode);
    }

    /// <inheritdoc />
    public async Task<MaxioCustomer> CreateCustomerAsync(NewMaxioCustomer customer, CancellationToken cancellationToken = default)
    {
        var baseUri = RequireApiBaseUri();
        var request = new HttpRequestMessage(HttpMethod.Post, new Uri(baseUri, "customers.json"))
        {
            Content = JsonContent(new { customer })
        };

        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessOrThrowAsync(response, "createCustomer", cancellationToken).ConfigureAwait(false);

        var envelope = await ReadContentAsync<CustomerEnvelope>(response, "createCustomer", cancellationToken).ConfigureAwait(false);
        return envelope.Customer
            ?? throw new MaxioBillingException(
                "Maxio returned a create-customer response without a customer object.",
                (int)response.StatusCode);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        var baseUri = RequireApiBaseUri();
        var request = new HttpRequestMessage(HttpMethod.Get,
            new Uri(baseUri, $"customers/{customerId}/subscriptions.json"));

        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessOrThrowAsync(response, "listCustomerSubscriptions", cancellationToken).ConfigureAwait(false);

        var envelope = await ReadContentAsync<List<SubscriptionEnvelope>>(response, "listCustomerSubscriptions", cancellationToken).ConfigureAwait(false);
        return envelope
            .Where(e => e.Subscription is not null)
            .Select(e => e.Subscription!)
            .ToList();
    }

    /// <inheritdoc />
    public async Task<MaxioSubscription> CreateSubscriptionAsync(NewMaxioSubscription subscription, CancellationToken cancellationToken = default)
    {
        var baseUri = RequireApiBaseUri();

        // eShopOnWeb does not capture payment methods; enrollments use invoice (remittance)
        // collection so that no payment method needs to be on file at signup.
        subscription.PaymentCollectionMethod = RemittanceCollectionMethod;

        var request = new HttpRequestMessage(HttpMethod.Post, new Uri(baseUri, "subscriptions.json"))
        {
            Content = JsonContent(new { subscription })
        };

        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessOrThrowAsync(response, "createSubscription", cancellationToken).ConfigureAwait(false);

        var envelope = await ReadContentAsync<SubscriptionEnvelope>(response, "createSubscription", cancellationToken).ConfigureAwait(false);
        return envelope.Subscription
            ?? throw new MaxioBillingException(
                "Maxio returned a create-subscription response without a subscription object.",
                (int)response.StatusCode);
    }

    private Uri RequireApiBaseUri()
    {
        if (string.IsNullOrWhiteSpace(_options.Value.ApiKey))
        {
            throw new MaxioConfigurationException(
                $"Maxio billing is not configured: '{MaxioOptions.SectionName}:ApiKey' is missing. " +
                "Provide it via user-secrets, appsettings or the MAXIO_API_KEY environment variable.");
        }

        return _options.Value.BaseUri
            ?? throw new MaxioConfigurationException(
                $"Maxio billing is not configured: neither '{MaxioOptions.SectionName}:BaseUrl' nor " +
                $"'{MaxioOptions.SectionName}:Subdomain' is set, so no API base address can be derived.");
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            return await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            // HttpClient timeout — the caller did not cancel.
            throw new MaxioBillingException("The request to the Maxio API timed out.", ex, isTimeout: true);
        }
        catch (HttpRequestException ex)
        {
            throw new MaxioBillingException($"Failed to reach the Maxio API: {ex.Message}", ex);
        }
    }

    private static async Task EnsureSuccessOrThrowAsync(HttpResponseMessage response, string operation, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var errors = await ParseErrorMessagesAsync(response, cancellationToken).ConfigureAwait(false);
        var detail = errors.Count > 0 ? $" Errors: {string.Join(" ", errors)}" : string.Empty;
        throw new MaxioBillingException(
            $"Maxio API call '{operation}' failed with status {(int)response.StatusCode}.{detail}",
            (int)response.StatusCode,
            errors);
    }

    private static async Task<T> ReadContentAsync<T>(HttpResponseMessage response, string operation, CancellationToken cancellationToken)
    {
        try
        {
            var payload = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var result = JsonSerializer.Deserialize<T>(payload, JsonOptions);
            return result
                ?? throw new MaxioBillingException(
                    $"Maxio API call '{operation}' returned a response body that could not be deserialized.",
                    (int)response.StatusCode);
        }
        catch (JsonException ex)
        {
            throw new MaxioBillingException(
                $"Maxio API call '{operation}' returned a response body that could not be parsed as JSON.",
                ex,
                (int)response.StatusCode);
        }
    }

    /// <summary>
    /// Extracts human-readable messages from a Maxio error response. The specification's
    /// error model is {"errors": [...]}, whose entries may be strings, objects keyed by
    /// attribute name, or nested arrays; all string leaves are collected.
    /// </summary>
    private static async Task<IReadOnlyList<string>> ParseErrorMessagesAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            if (response.Content is null)
            {
                return Array.Empty<string>();
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(json))
            {
                return Array.Empty<string>();
            }

            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("errors", out var errorsElement))
            {
                var messages = new List<string>();
                AppendErrorStrings(errorsElement, messages);
                if (messages.Count > 0)
                {
                    return messages;
                }
            }

            return new List<string> { Truncate(json) };
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ObjectDisposedException or TaskCanceledException)
        {
            return Array.Empty<string>();
        }
    }

    private static void AppendErrorStrings(JsonElement element, List<string> messages)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                var value = element.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    messages.Add(value!);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    AppendErrorStrings(item, messages);
                }
                break;
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    AppendErrorStrings(property.Value, messages);
                }
                break;
        }
    }

    private static string Truncate(string value, int maxLength = 500)
        => value.Length <= maxLength ? value : value.Substring(0, maxLength) + "...";

    private static HttpContent JsonContent(object payload)
        => new StringContent(JsonSerializer.Serialize(payload, JsonOptions), Encoding.UTF8, "application/json");

    // Response envelopes: list endpoints return arrays of single-key wrappers and
    // single-resource endpoints return one wrapper, exactly as defined by the
    // Maxio OpenAPI specification (e.g. {"product": {...}}, {"subscription": {...}}).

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
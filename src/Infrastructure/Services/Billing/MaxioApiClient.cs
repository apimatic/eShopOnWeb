using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Services.Billing;

/// <summary>
/// Thin HTTP client for the Maxio Advanced Billing REST API
/// (https://{site}.chargify.com, Basic auth with the API key as username and "X" as password).
/// Only the operations needed by the subscription-billing integration are implemented.
/// Contract verified against the official API reference and live sandbox calls.
/// </summary>
public sealed class MaxioApiClient
{
    public const string HttpClientName = "Maxio";

    private const int MaxPageSize = 200;
    private const int MaxPages = 20; // safety valve for pagination loops

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _httpClient;
    private readonly MaxioOptions _options;

    public MaxioApiClient(HttpClient httpClient, IOptions<MaxioOptions> options)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
    }

    /// <summary>
    /// Resolves the API base URI: <see cref="MaxioOptions.BaseUrl"/> verbatim when set,
    /// otherwise derived from the subdomain (US hosting).
    /// </summary>
    public Uri ResolveBaseUri()
    {
        if (!string.IsNullOrWhiteSpace(_options.BaseUrl))
        {
            if (Uri.TryCreate(_options.BaseUrl.TrimEnd('/'), UriKind.Absolute, out var configured))
            {
                return configured;
            }
            throw new InvalidOperationException($"Maxio:BaseUrl '{_options.BaseUrl}' is not a valid absolute URL.");
        }

        if (string.IsNullOrWhiteSpace(_options.Subdomain))
        {
            throw new InvalidOperationException(
                "Maxio is not configured: set Maxio:BaseUrl or Maxio:Subdomain " +
                "(see src/PublicApi/README.md for the expected configuration keys).");
        }

        return new Uri($"https://{_options.Subdomain.TrimEnd('.')}.chargify.com");
    }

    /// <summary>
    /// Lists products (plans) in a product family, identified either by numeric id or by
    /// "handle:{handle}". Archived products are excluded. Paginates transparently.
    /// </summary>
    public async Task<IReadOnlyList<MaxioProduct>> ListFamilyProductsAsync(string familyIdOrHandle, CancellationToken cancellationToken = default)
    {
        ValidateFamilyIdentifier(familyIdOrHandle);

        var products = new List<MaxioProduct>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var url = $"product_families/{familyIdOrHandle}/products.json" +
                      $"?per_page={MaxPageSize}&page={page}";
            var envelopes = await GetAsync<List<MaxioProductEnvelope>>(url, cancellationToken).ConfigureAwait(false);
            if (envelopes is null || envelopes.Count == 0)
            {
                break;
            }
            foreach (var envelope in envelopes)
            {
                if (envelope.Product is { ArchivedAt: null })
                {
                    products.Add(envelope.Product);
                }
            }
            if (envelopes.Count < MaxPageSize)
            {
                break;
            }
        }
        return products;
    }

    /// <summary>
    /// Looks up a customer by their unique reference. Returns <c>null</c> when no
    /// customer with that reference exists (Maxio answers 404).
    /// </summary>
    public async Task<MaxioCustomer?> LookupCustomerAsync(string reference, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(reference))
        {
            throw new ArgumentException("Customer reference must not be empty.", nameof(reference));
        }

        var url = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        using var response = await SendAsync(HttpMethod.Get, url, content: null, allowNotFound: true, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }

        var payload = await DeserializeAsync<MaxioCustomerEnvelope>(response, cancellationToken).ConfigureAwait(false);
        return payload?.Customer ?? throw new MaxioApiException(
            response.StatusCode, "Maxio customer lookup returned an empty payload.", responseBody: null);
    }

    /// <summary>
    /// Creates a customer. Maxio enforces uniqueness of <c>reference</c>; a duplicate
    /// reference fails with 422 (use <see cref="LookupCustomerAsync"/> to reconcile races).
    /// </summary>
    public async Task<MaxioCustomer> CreateCustomerAsync(string reference, string email, string firstName, string lastName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(reference))
        {
            throw new ArgumentException("Customer reference must not be empty.", nameof(reference));
        }

        var body = new
        {
            customer = new
            {
                reference,
                email,
                first_name = firstName,
                last_name = lastName
            }
        };

        using var response = await SendAsync(HttpMethod.Post, "customers.json", ToJsonContent(body), allowNotFound: false, cancellationToken).ConfigureAwait(false);
        var payload = await DeserializeAsync<MaxioCustomerEnvelope>(response, cancellationToken).ConfigureAwait(false);
        return payload?.Customer ?? throw new MaxioApiException(response.StatusCode, "Maxio customer creation returned an empty payload.");
    }

    /// <summary>
    /// Lists all subscriptions of a customer.
    /// </summary>
    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(HttpMethod.Get, $"customers/{customerId}/subscriptions.json", content: null, allowNotFound: false, cancellationToken).ConfigureAwait(false);
        var envelopes = await DeserializeAsync<List<MaxioSubscriptionEnvelope>>(response, cancellationToken).ConfigureAwait(false);
        var subscriptions = new List<MaxioSubscription>();
        if (envelopes != null)
        {
            foreach (var envelope in envelopes)
            {
                if (envelope.Subscription != null)
                {
                    subscriptions.Add(envelope.Subscription);
                }
            }
        }
        return subscriptions;
    }

    /// <summary>
    /// Creates a subscription for an existing customer and product handle.
    /// </summary>
    public async Task<MaxioSubscription> CreateSubscriptionAsync(long customerId, string productHandle, string paymentCollectionMethod, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(productHandle))
        {
            throw new ArgumentException("Product handle must not be empty.", nameof(productHandle));
        }

        var body = new
        {
            subscription = new
            {
                customer_id = customerId,
                product_handle = productHandle,
                payment_collection_method = paymentCollectionMethod
            }
        };

        using var response = await SendAsync(HttpMethod.Post, "subscriptions.json", ToJsonContent(body), allowNotFound: false, cancellationToken).ConfigureAwait(false);
        var payload = await DeserializeAsync<MaxioSubscriptionEnvelope>(response, cancellationToken).ConfigureAwait(false);
        return payload?.Subscription ?? throw new MaxioApiException(response.StatusCode, "Maxio subscription creation returned an empty payload.");
    }

    private static StringContent ToJsonContent(object body) =>
        new(JsonSerializer.Serialize(body, JsonOptions), Encoding.UTF8, "application/json");

    private async Task<T?> GetAsync<T>(string relativeUrl, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get, relativeUrl, content: null, allowNotFound: false, cancellationToken).ConfigureAwait(false);
        return await DeserializeAsync<T>(response, cancellationToken).ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string relativeUrl, HttpContent? content, bool allowNotFound, CancellationToken cancellationToken)
    {
        var baseUri = ResolveBaseUri();
        if (string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            throw new InvalidOperationException(
                "Maxio is not configured: set Maxio:ApiKey (see src/PublicApi/README.md for the expected configuration keys).");
        }

        using var request = new HttpRequestMessage(method, new Uri(baseUri, relativeUrl));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        // Maxio Advanced Billing uses HTTP Basic auth: API key as username, "X" as password.
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ApiKey}:X"));
        request.Headers.TryAddWithoutValidation("Authorization", $"Basic {credentials}");

        if (content != null)
        {
            request.Content = content;
        }

        var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode && !(allowNotFound && response.StatusCode == System.Net.HttpStatusCode.NotFound))
        {
            var body = await SafeReadAsStringAsync(response, cancellationToken).ConfigureAwait(false);
            throw new MaxioApiException(response.StatusCode, ExtractErrorMessage(response.StatusCode, body), ParseErrors(body), body);
        }

        return response;
    }

    private static async Task<T?> DeserializeAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        return await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string> SafeReadAsStringAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// Maxio error payloads are {"errors": [...]} or {"errors": {"attr": {"base": [...]}}}.
    /// Produce a single human-readable message; keep the individual errors on the exception.
    /// </summary>
    private static string ExtractErrorMessage(System.Net.HttpStatusCode statusCode, string body)
    {
        var errors = ParseErrors(body);
        if (errors.Count > 0)
        {
            return $"Maxio API request failed ({(int)statusCode}): {string.Join(" | ", errors)}";
        }
        return $"Maxio API request failed with status {(int)statusCode}.";
    }

    private static IReadOnlyList<string> ParseErrors(string body)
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
                CollectStrings(errorsElement, errors);
            }
        }
        catch (JsonException)
        {
            // Non-JSON error body (e.g. gateway HTML); message falls back to status text.
        }

        return errors;
    }

    private static void CollectStrings(JsonElement element, List<string> results)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                var value = element.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    results.Add(value);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    CollectStrings(item, results);
                }
                break;
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    CollectStrings(property.Value, results);
                }
                break;
        }
    }

    /// <summary>
    /// Guards against path injection into the product_families segment:
    /// accepts a numeric id or "handle:{handle}" with safe handle characters.
    /// </summary>
    private static void ValidateFamilyIdentifier(string familyIdOrHandle)
    {
        if (string.IsNullOrWhiteSpace(familyIdOrHandle))
        {
            throw new ArgumentException("Product family identifier must not be empty.", nameof(familyIdOrHandle));
        }

        var identifier = familyIdOrHandle.StartsWith("handle:", StringComparison.OrdinalIgnoreCase)
            ? familyIdOrHandle["handle:".Length..]
            : familyIdOrHandle;

        if (identifier.Length == 0 || identifier.Length > 128 ||
            !identifier.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
        {
            throw new ArgumentException(
                $"Invalid product family identifier '{familyIdOrHandle}'. Expected a numeric id or 'handle:{{handle}}' with letters, digits, '-' or '_'.",
                nameof(familyIdOrHandle));
        }
    }
}
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Typed HTTP client for the subset of the Maxio Advanced Billing API used by the
/// eShopOnWeb subscription capability. Every endpoint, parameter, request body and
/// response shape implemented here is taken from the authoritative OpenAPI
/// specification in maxio-spec/maxio:
///
///  - GET  /customers/lookup.json?reference=...        (Read Customer by Reference)
///  - POST /customers.json                             (Create Customer)
///  - GET  /product_families.json                      (List Product Families)
///  - GET  /product_families/{id}/products.json        (List Products for Product Family)
///  - GET  /customers/{id}/subscriptions.json          (List Customer Subscriptions)
///  - POST /subscriptions.json                         (Create Subscription)
///
/// Authentication is the spec's BasicAuth scheme: the username is the API key and
/// the password is "x".
/// </summary>
public class MaxioClient
{
    /// <summary>Per the Maxio spec's BasicAuth security scheme, the password is always "x".</summary>
    private const string BasicAuthPassword = "x";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly MaxioOptions _options;

    public MaxioClient(HttpClient httpClient, IOptions<MaxioOptions> options)
    {
        _httpClient = httpClient;
        _options = options.Value;
    }

    /// <summary>GET /customers/lookup.json — returns the customer with the given reference, or null when not found.</summary>
    public async Task<MaxioCustomer?> GetCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(cancellationToken,
            () => new HttpRequestMessage(HttpMethod.Get, $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}"));

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        EnsureSuccess(response);
        var envelope = await DeserializeAsync<CustomerEnvelope>(response, cancellationToken);
        return envelope?.Customer;
    }

    /// <summary>POST /customers.json — creates a customer. The reference value must be unique per site.</summary>
    public async Task<MaxioCustomer> CreateCustomerAsync(string reference, string firstName, string lastName, string email,
        CancellationToken cancellationToken = default)
    {
        var body = new CreateCustomerRequestBody
        {
            Customer = new CreateCustomerBody
            {
                Reference = reference,
                FirstName = firstName,
                LastName = lastName,
                Email = email
            }
        };

        using var response = await SendAsync(cancellationToken,
            () => new HttpRequestMessage(HttpMethod.Post, "customers.json") { Content = JsonContent.Create(body, null, JsonOptions) });

        EnsureSuccess(response);
        var envelope = await DeserializeAsync<CustomerEnvelope>(response, cancellationToken);
        return envelope?.Customer ?? throw new MaxioApiException((int)response.StatusCode, new[] { "Maxio returned an empty customer response." }, null);
    }

    /// <summary>GET /product_families.json — lists all product families on the site.</summary>
    public async Task<IReadOnlyList<MaxioProductFamily>> ListProductFamiliesAsync(CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(cancellationToken,
            () => new HttpRequestMessage(HttpMethod.Get, "product_families.json"));

        EnsureSuccess(response);
        var envelopes = await DeserializeAsync<List<ProductFamilyEnvelope>>(response, cancellationToken) ?? new List<ProductFamilyEnvelope>();
        return envelopes.Select(e => e.ProductFamily).Where(f => f is not null).Select(f => f!).ToList();
    }

    /// <summary>GET /product_families/{product_family_id}/products.json — lists the products (plans) of a family.</summary>
    public async Task<IReadOnlyList<MaxioProduct>> ListProductsForProductFamilyAsync(int productFamilyId, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(cancellationToken,
            () => new HttpRequestMessage(HttpMethod.Get, $"product_families/{productFamilyId}/products.json"));

        EnsureSuccess(response);
        var envelopes = await DeserializeAsync<List<ProductEnvelope>>(response, cancellationToken) ?? new List<ProductEnvelope>();
        return envelopes.Select(e => e.Product).Where(p => p is not null).Select(p => p!).ToList();
    }

    /// <summary>GET /customers/{customer_id}/subscriptions.json — lists all subscriptions of a customer.</summary>
    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(cancellationToken,
            () => new HttpRequestMessage(HttpMethod.Get, $"customers/{customerId}/subscriptions.json"));

        EnsureSuccess(response);
        var envelopes = await DeserializeAsync<List<SubscriptionEnvelope>>(response, cancellationToken) ?? new List<SubscriptionEnvelope>();
        return envelopes.Select(e => e.Subscription).Where(s => s is not null).Select(s => s!).ToList();
    }

    /// <summary>POST /subscriptions.json — enrolls a customer in a product (plan).</summary>
    public async Task<MaxioSubscription> CreateSubscriptionAsync(string productHandle, int customerId, string? reference,
        string? paymentCollectionMethod = null, CancellationToken cancellationToken = default)
    {
        var body = new CreateSubscriptionRequestBody
        {
            Subscription = new CreateSubscriptionBody
            {
                ProductHandle = productHandle,
                CustomerId = customerId,
                Reference = reference,
                PaymentCollectionMethod = paymentCollectionMethod
            }
        };

        using var response = await SendAsync(cancellationToken,
            () => new HttpRequestMessage(HttpMethod.Post, "subscriptions.json") { Content = JsonContent.Create(body, null, JsonOptions) });

        EnsureSuccess(response);
        var envelope = await DeserializeAsync<SubscriptionEnvelope>(response, cancellationToken);
        return envelope?.Subscription ?? throw new MaxioApiException((int)response.StatusCode, new[] { "Maxio returned an empty subscription response." }, null);
    }

    private async Task<HttpResponseMessage> SendAsync(CancellationToken cancellationToken, Func<HttpRequestMessage> requestFactory)
    {
        EnsureConfigured();

        // Resolve (and validate) the base address per call so configuration errors surface
        // as MaxioNotConfiguredException and BaseUrl overrides take effect immediately.
        // The URI is composed per request rather than assigned to HttpClient.BaseAddress,
        // which may only be set before the first request on a given HttpClient instance.
        var baseUri = _options.ResolveBaseUri();
        if (!baseUri.AbsoluteUri.EndsWith("/", StringComparison.Ordinal))
        {
            baseUri = new Uri(baseUri.AbsoluteUri + "/", UriKind.Absolute);
        }

        var request = requestFactory();
        request.RequestUri = new Uri(baseUri, request.RequestUri!);
        request.Headers.Accept.ParseAdd("application/json");

        var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_options.ApiKey}:{BasicAuthPassword}"));
        request.Headers.TryAddWithoutValidation("Authorization", $"Basic {credentials}");

        return await _httpClient.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
    }

    private void EnsureConfigured()
    {
        if (string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            throw new MaxioNotConfiguredException(
                "Maxio is not configured: set Maxio:ApiKey (env MAXIO_API_KEY) or the equivalent user-secret.");
        }

        // Validates the base URL configuration eagerly so misconfiguration surfaces as 503, not a confusing HTTP error.
        _ = _options.ResolveBaseUri();
    }

    private static void EnsureSuccess(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        string? body = null;
        try
        {
            body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        }
        catch (Exception)
        {
            // Body is best-effort; the status code alone is still actionable.
        }

        throw new MaxioApiException((int)response.StatusCode, MaxioErrorParser.ExtractErrors(body), body);
    }

    private static async Task<T?> DeserializeAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
        where T : class
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken);
        }
        catch (JsonException ex)
        {
            throw new MaxioApiException((int)response.StatusCode, new[] { $"Could not parse the Maxio response: {ex.Message}" }, null);
        }
    }
}
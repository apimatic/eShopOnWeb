using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Maxio.Models;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Maxio;

/// <summary>
/// HTTP client for the Maxio Advanced Billing API, built strictly against the
/// Maxio OpenAPI specification in maxio-spec/.
///
/// Contract details implemented here (all from the spec):
///   * Base address: Maxio:BaseUrl when configured, otherwise the spec's server
///     template https://{site}.chargify.com with {site} = Maxio:Subdomain.
///   * Authentication: HTTP Basic, username = API key, password = "x"
///     (components.securitySchemes.BasicAuth).
///   * JSON in snake_case (spec request/response examples); responses are wrapped
///     in single-key envelopes ("customer", "product", "subscription").
///   * Errors: non-2xx bodies carry an "errors" member (list/map/string), which is
///     flattened onto <see cref="MaxioApiException"/>.
///   * GET /customers/lookup.json returns 404 with an empty body when no customer
///     matches the reference (spec: findSubscription/readCustomerByReference 404).
/// </summary>
public sealed class MaxioClient : IMaxioClient
{
    public const string HttpClientName = "maxio";

    private const int ProductsPageSize = 200; // spec: per_page maximum is 200
    private const int MaxProductPages = 25;   // safety cap: 5,000 products

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly MaxioOptions _options;

    public MaxioClient(IHttpClientFactory httpClientFactory, IOptions<MaxioOptions> options)
    {
        _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(reference))
        {
            throw new ArgumentException("Customer reference must not be empty.", nameof(reference));
        }

        var request = new HttpRequestMessage(HttpMethod.Get,
            ResolveUri($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}"));

        using var response = await SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, cancellationToken);
        var envelope = await ReadFromJsonAsync<CustomerEnvelope>(response, cancellationToken);
        return envelope?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(CreateMaxioCustomerRequest request, CancellationToken cancellationToken = default)
    {
        if (request is null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        var httpRequest = new HttpRequestMessage(HttpMethod.Post, ResolveUri("customers.json"))
        {
            Content = JsonContent(new CreateMaxioCustomerEnvelope { Customer = request }),
        };

        using var response = await SendAsync(httpRequest, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        var envelope = await ReadFromJsonAsync<CustomerEnvelope>(response, cancellationToken)
            ?? throw new MaxioApiException((int)response.StatusCode, Array.Empty<string>(), "Maxio returned an empty customer response.");

        return envelope.Customer
            ?? throw new MaxioApiException((int)response.StatusCode, Array.Empty<string>(), "Maxio returned a customer response without a customer body.");
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(CancellationToken cancellationToken = default)
    {
        var products = new List<MaxioProduct>();
        for (var page = 1; page <= MaxProductPages; page++)
        {
            var request = new HttpRequestMessage(HttpMethod.Get,
                ResolveUri($"products.json?per_page={ProductsPageSize}&page={page}"));

            using var response = await SendAsync(request, cancellationToken);
            await EnsureSuccessAsync(response, cancellationToken);

            var envelope = await ReadFromJsonAsync<List<ProductEnvelope>>(response, cancellationToken);
            if (envelope is null || envelope.Count == 0)
            {
                break;
            }

            products.AddRange(envelope.Where(item => item.Product is not null).Select(item => item.Product!));

            if (envelope.Count < ProductsPageSize)
            {
                break;
            }
        }

        return products;
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        var request = new HttpRequestMessage(HttpMethod.Get,
            ResolveUri($"customers/{customerId}/subscriptions.json"));

        using var response = await SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);

        var envelope = await ReadFromJsonAsync<List<SubscriptionEnvelope>>(response, cancellationToken);
        if (envelope is null)
        {
            return Array.Empty<MaxioSubscription>();
        }

        return envelope.Where(item => item.Subscription is not null)
            .Select(item => item.Subscription!)
            .ToList();
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(CreateMaxioSubscriptionRequest request, CancellationToken cancellationToken = default)
    {
        if (request is null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        var httpRequest = new HttpRequestMessage(HttpMethod.Post, ResolveUri("subscriptions.json"))
        {
            Content = JsonContent(new CreateMaxioSubscriptionEnvelope { Subscription = request }),
        };

        using var response = await SendAsync(httpRequest, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);

        var envelope = await ReadFromJsonAsync<SubscriptionEnvelope>(response, cancellationToken)
            ?? throw new MaxioApiException((int)response.StatusCode, Array.Empty<string>(), "Maxio returned an empty subscription response.");

        return envelope.Subscription
            ?? throw new MaxioApiException((int)response.StatusCode, Array.Empty<string>(), "Maxio returned a subscription response without a subscription body.");
    }

    private Uri ResolveUri(string relativePath) => new(_options.ResolveBaseAddress(), relativePath);

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var client = _httpClientFactory.CreateClient(HttpClientName);

        // Spec: components.securitySchemes.BasicAuth — username is the API key, password is "x".
        var apiKey = _options.ApiKey;
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException(
                "Maxio is not configured: set Maxio:ApiKey (environment variable MAXIO_API_KEY).");
        }

        var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{apiKey}:x"));
        request.Headers.TryAddWithoutValidation("Authorization", $"Basic {credentials}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        try
        {
            return await client.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            throw new MaxioApiException(0, Array.Empty<string>(),
                $"Could not reach the Maxio API at {_options.ResolveBaseAddress().Authority}: {ex.Message}");
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MaxioApiException(0, Array.Empty<string>(),
                $"Timed out calling the Maxio API at {_options.ResolveBaseAddress().Authority}: {ex.Message}");
        }
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        IReadOnlyList<string> errors = Array.Empty<string>();
        try
        {
            var errorEnvelope = await response.Content.ReadFromJsonAsync<MaxioErrorEnvelope>(MaxioJson.Options, cancellationToken);
            errors = errorEnvelope?.FlattenErrors() ?? Array.Empty<string>();
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or NotSupportedException)
        {
            // Fall back to the raw body below when the error payload is not the expected JSON shape.
        }

        if (errors.Count == 0 && !string.IsNullOrWhiteSpace(body))
        {
            errors = new[] { body };
        }

        throw new MaxioApiException((int)response.StatusCode, errors,
            $"Maxio API request failed with status code {(int)response.StatusCode}.");
    }

    private static async Task<T?> ReadFromJsonAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
        where T : class
    {
        return await response.Content.ReadFromJsonAsync<T>(MaxioJson.Options, cancellationToken);
    }

    private static StringContent JsonContent<T>(T value) =>
        new(System.Text.Json.JsonSerializer.Serialize(value, MaxioJson.Options), Encoding.UTF8, "application/json");
}
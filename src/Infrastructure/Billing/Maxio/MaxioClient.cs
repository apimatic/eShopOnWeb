using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// HTTP client for the Maxio Advanced Billing API, implemented strictly against the
/// Maxio OpenAPI specification (maxio-spec/maxio/openapi.yaml):
/// <list type="bullet">
/// <item>Authentication: HTTP Basic, username = API key, password = "x" (spec securitySchemes.BasicAuth).</item>
/// <item>Server: https://{site}.chargify.com (spec servers), overridable via Maxio:BaseUrl.</item>
/// <item>Content type: application/json; errors follow the spec's Error-List-Response models.</item>
/// </list>
/// </summary>
public class MaxioClient : IMaxioClient
{
    /// <summary>The literal password required by the spec's BasicAuth scheme ("The password is x").</summary>
    private const string BasicAuthPassword = "x";

    private const int MaxPageSize = 200; // per_page maximum per the spec's per-page parameter
    private const int MaxPages = 50;     // safety cap for the pagination loop

    private readonly HttpClient _httpClient;
    private readonly MaxioOptions _options;
    private readonly IAppLogger<MaxioClient> _logger;
    private readonly string _authorizationHeaderValue;
    private readonly Uri _baseAddress;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    public MaxioClient(HttpClient httpClient, IOptions<MaxioOptions> options, IAppLogger<MaxioClient> logger)
    {
        _httpClient = httpClient;
        _options = options.Value; // resolves validated options; fails fast when misconfigured
        _baseAddress = options.Value.ResolveBaseAddress();
        _logger = logger;
        _authorizationHeaderValue = Convert.ToBase64String(
            Encoding.UTF8.GetBytes($"{_options.ApiKey}:{BasicAuthPassword}"));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MaxioProduct>> ListProductsForProductFamilyAsync(
        string productFamilyHandle, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(productFamilyHandle);

        var products = new List<MaxioProduct>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var url = $"product_families/handle:{Uri.EscapeDataString(productFamilyHandle)}/products.json" +
                      $"?per_page={MaxPageSize}&page={page}";
            var batch = await GetAsync<List<MaxioProductResponse>>("listProductsForProductFamily", url, cancellationToken);

            foreach (var envelope in batch)
            {
                if (envelope.Product is not null)
                {
                    products.Add(envelope.Product);
                }
            }

            if (batch.Count < MaxPageSize)
            {
                break; // last page
            }
        }

        return products;
    }

    /// <inheritdoc />
    public async Task<MaxioProduct?> GetProductByHandleAsync(string productHandle, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(productHandle);

        var url = $"products/handle/{Uri.EscapeDataString(productHandle)}.json";
        var response = await GetOrNullAsync<MaxioProductResponse>("readProductByHandle", url, cancellationToken);
        return response?.Product;
    }

    /// <inheritdoc />
    public async Task<MaxioCustomer?> GetCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reference);

        var url = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var response = await GetOrNullAsync<MaxioCustomerResponse>("readCustomerByReference", url, cancellationToken);
        return response?.Customer;
    }

    /// <inheritdoc />
    public async Task<MaxioCustomer> CreateCustomerAsync(
        string firstName, string lastName, string email, string reference, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(firstName);
        ArgumentException.ThrowIfNullOrWhiteSpace(lastName);
        ArgumentException.ThrowIfNullOrWhiteSpace(email);
        ArgumentException.ThrowIfNullOrWhiteSpace(reference);

        var request = new MaxioCreateCustomerRequest
        {
            Payload = new MaxioCustomerCreate
            {
                FirstName = firstName,
                LastName = lastName,
                Email = email,
                Reference = reference
            }
        };

        using var response = await SendAsync(HttpMethod.Post, "customers.json", request, "createCustomer", cancellationToken);
        var envelope = await ReadAsync<MaxioCustomerResponse>(response, "createCustomer", cancellationToken);
        return envelope?.Customer ?? throw new MaxioApiException(
            (int)response.StatusCode, "createCustomer", null,
            "The API returned a success status without a customer payload.");
    }

    /// <inheritdoc />
    public async Task<MaxioSubscription?> GetSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reference);

        var url = $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var response = await GetOrNullAsync<MaxioSubscriptionResponse>("findSubscription", url, cancellationToken);
        return response?.Subscription;
    }

    /// <inheritdoc />
    public async Task<MaxioSubscription> CreateSubscriptionAsync(
        string productHandle, string customerReference, string reference, MaxioCreditCardAttributes? creditCardAttributes = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(productHandle);
        ArgumentException.ThrowIfNullOrWhiteSpace(customerReference);
        ArgumentException.ThrowIfNullOrWhiteSpace(reference);

        var request = new MaxioCreateSubscriptionRequest
        {
            Payload = new MaxioSubscriptionCreate
            {
                ProductHandle = productHandle,
                CustomerReference = customerReference,
                Reference = reference,
                CreditCardAttributes = creditCardAttributes
            }
        };

        using var response = await SendAsync(HttpMethod.Post, "subscriptions.json", request, "createSubscription", cancellationToken);
        var envelope = await ReadAsync<MaxioSubscriptionResponse>(response, "createSubscription", cancellationToken);
        return envelope?.Subscription ?? throw new MaxioApiException(
            (int)response.StatusCode, "createSubscription", null,
            "The API returned a success status without a subscription payload.");
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(
        int customerId, CancellationToken cancellationToken = default)
    {
        if (customerId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(customerId), customerId, "A positive customer id is required.");
        }

        var url = $"customers/{customerId}/subscriptions.json?per_page={MaxPageSize}";
        var batch = await GetAsync<List<MaxioSubscriptionResponse>>("listCustomerSubscriptions", url, cancellationToken);

        return batch.Where(envelope => envelope.Subscription is not null)
            .Select(envelope => envelope.Subscription!)
            .ToList();
    }

    private async Task<T> GetAsync<T>(string operation, string url, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get, url, payload: null, operation, cancellationToken);
        return await ReadAsync<T>(response, operation, cancellationToken)
               ?? throw new MaxioApiException((int)response.StatusCode, operation, null,
                   "The API returned a success status without a payload.");
    }

    private async Task<T?> GetOrNullAsync<T>(string operation, string url, CancellationToken cancellationToken)
        where T : class
    {
        // Lookup endpoints in the spec answer 404 (empty body) for "not found"; that is
        // an expected outcome here, not an error.
        using var response = await SendAsync(HttpMethod.Get, url, payload: null, operation, cancellationToken, allowNotFound: true);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }

        return await ReadAsync<T>(response, operation, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method, string url, object? payload, string operation, CancellationToken cancellationToken,
        bool allowNotFound = false)
    {
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", _authorizationHeaderValue);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (payload is not null)
        {
            request.Content = new StringContent(
                JsonSerializer.Serialize(payload, SerializerOptions), Encoding.UTF8, "application/json");
        }

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            // Transport-level failure (DNS, connect, timeout, cancellation).
            _logger.LogWarning("Maxio API call {Operation} to {BaseAddress} failed at the transport level: {Error}",
                operation, _baseAddress, ex.Message);
            throw;
        }

        if (!response.IsSuccessStatusCode &&
            !(allowNotFound && response.StatusCode == System.Net.HttpStatusCode.NotFound))
        {
            var statusCode = (int)response.StatusCode;
            var rawBody = await SafeReadBodyAsync(response, cancellationToken);
            var errors = MaxioErrorParser.Parse(rawBody);

            _logger.LogWarning("Maxio API call {Operation} failed with HTTP {StatusCode}: {Errors}",
                operation, statusCode,
                errors.Count > 0 ? string.Join("; ", errors) : rawBody ?? "(no response body)");

            response.Dispose();
            throw new MaxioApiException(statusCode, operation, errors, rawBody);
        }

        return response;
    }

    private static async Task<T?> ReadAsync<T>(HttpResponseMessage response, string operation, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        try
        {
            return await JsonSerializer.DeserializeAsync<T>(stream, cancellationToken: cancellationToken);
        }
        catch (JsonException ex)
        {
            throw new MaxioApiException((int)response.StatusCode, operation, null,
                $"The API returned a success status with an unreadable payload: {ex.Message}");
        }
    }

    private static async Task<string?> SafeReadBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            return await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException)
        {
            return null;
        }
    }
}
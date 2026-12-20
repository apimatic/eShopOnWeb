using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Subscriptions.Maxio;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// HTTP implementation of <see cref="IMaxioClient"/>.
///
/// Maxio Advanced Billing uses HTTP Basic auth with the API key as the username
/// and the literal password "x" against https://{subdomain}.chargify.com
/// (or https://{subdomain}.ebilling.maxio.com for EU sites). The base address and
/// Authorization header are configured once on the typed HttpClient in Program.cs.
/// </summary>
public sealed class MaxioClient : IMaxioClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly ILogger<MaxioClient> _logger;

    public MaxioClient(HttpClient httpClient, ILogger<MaxioClient> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsInFamilyAsync(string familyHandle, CancellationToken cancellationToken = default)
    {
        var path = $"product_families/handle:{Escape(familyHandle)}/products.json?per_page=200";
        // The list endpoint returns an array of { "product": ... } envelopes.
        var envelopes = await SendAsync<List<MaxioProductEnvelope>>(HttpMethod.Get, path, null, cancellationToken);
        var products = envelopes?.Select(e => e.Product).Where(p => p is not null).Select(p => p!).ToList()
            ?? new List<MaxioProduct>();
        _logger.LogDebug("Maxio returned {Count} products for family {FamilyHandle}.", products.Count, familyHandle);
        return products;
    }

    public async Task<MaxioProduct?> GetProductByHandleAsync(string handle, CancellationToken cancellationToken = default)
    {
        var path = $"products/handle/{Escape(handle)}.json";
        var envelope = await SendAsync<MaxioProductEnvelope>(HttpMethod.Get, path, null, cancellationToken, allowNotFound: true);
        return envelope?.Product;
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var path = $"customers/lookup.json?reference={Escape(reference)}";
        var envelope = await SendAsync<MaxioCustomerEnvelope>(HttpMethod.Get, path, null, cancellationToken, allowNotFound: true);
        return envelope?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioNewCustomer customer, CancellationToken cancellationToken = default)
    {
        var body = new
        {
            customer = new
            {
                first_name = customer.FirstName,
                last_name = customer.LastName,
                email = customer.Email,
                reference = customer.Reference
            }
        };

        var envelope = await SendAsync<MaxioCustomerEnvelope>(HttpMethod.Post, "customers.json", body, cancellationToken);
        return envelope?.Customer ?? throw new MaxioApiException(HttpStatusCode.BadGateway, "Maxio returned an empty customer response.");
    }

    public async Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var path = $"subscriptions/lookup.json?reference={Escape(reference)}";
        var envelope = await SendAsync<MaxioSubscriptionEnvelope>(HttpMethod.Get, path, null, cancellationToken, allowNotFound: true);
        return envelope?.Subscription;
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioNewSubscription subscription, CancellationToken cancellationToken = default)
    {
        var body = new
        {
            subscription = new
            {
                product_handle = subscription.ProductHandle,
                customer_reference = subscription.CustomerReference,
                reference = subscription.Reference,
                // Remittance collection lets a plan with no payment method on file
                // be subscribed through the API (no card capture / 3-DS required).
                payment_collection_method = subscription.PaymentCollectionMethod
            }
        };

        var envelope = await SendAsync<MaxioSubscriptionEnvelope>(HttpMethod.Post, "subscriptions.json", body, cancellationToken);
        return envelope?.Subscription ?? throw new MaxioApiException(HttpStatusCode.BadGateway, "Maxio returned an empty subscription response.");
    }

    public async Task<MaxioSubscription?> GetSubscriptionAsync(long subscriptionId, CancellationToken cancellationToken = default)
    {
        var path = $"subscriptions/{subscriptionId}.json";
        var envelope = await SendAsync<MaxioSubscriptionEnvelope>(HttpMethod.Get, path, null, cancellationToken, allowNotFound: true);
        return envelope?.Subscription;
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        var path = $"customers/{customerId}/subscriptions.json";
        // The list endpoint returns an array of { "subscription": ... } envelopes.
        var envelopes = await SendAsync<List<MaxioSubscriptionEnvelope>>(HttpMethod.Get, path, null, cancellationToken);
        return envelopes?.Select(e => e.Subscription).Where(s => s is not null).Select(s => s!).ToList()
            ?? new List<MaxioSubscription>();
    }

    private async Task<T?> SendAsync<T>(
        HttpMethod method,
        string path,
        object? body,
        CancellationToken cancellationToken,
        bool allowNotFound = false) where T : class
    {
        if (_httpClient.BaseAddress is null)
        {
            throw new MaxioConfigurationException(
                "Maxio billing is not configured. Set Maxio:ApiKey, Maxio:ProductFamilyHandle and "
                + "either Maxio:Subdomain or Maxio:BaseUrl in the Maxio configuration section.");
        }

        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        }

        _logger.LogDebug("Maxio {Method} {Path}", method, path);

        try
        {
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogDebug("Maxio {Method} {Path} -> {StatusCode}, {Length} bytes", method, path, response.StatusCode, content.Length);

            if (response.StatusCode == HttpStatusCode.NotFound && allowNotFound)
            {
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw BuildApiException(response.StatusCode, content);
            }

            if (string.IsNullOrWhiteSpace(content))
            {
                return null;
            }

            return JsonSerializer.Deserialize<T>(content, JsonOptions)
                ?? throw new MaxioApiException(HttpStatusCode.BadGateway, "Maxio returned a response that could not be read.");
        }
        catch (HttpRequestException ex)
        {
            throw new MaxioApiException(HttpStatusCode.BadGateway, $"Could not reach Maxio: {ex.Message}");
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MaxioApiException(HttpStatusCode.GatewayTimeout, $"Maxio request timed out: {ex.Message}");
        }
        catch (JsonException ex)
        {
            throw new MaxioApiException(HttpStatusCode.BadGateway, $"Maxio returned invalid JSON: {ex.Message}");
        }
    }

    private static MaxioApiException BuildApiException(HttpStatusCode statusCode, string content)
    {
        List<string>? errors = null;
        string? apiError = null;
        string? apiMessage = null;

        if (!string.IsNullOrWhiteSpace(content))
        {
            try
            {
                var errorResponse = JsonSerializer.Deserialize<MaxioErrorResponse>(content, JsonOptions);
                errors = errorResponse?.Errors?.Where(e => !string.IsNullOrWhiteSpace(e)).ToList();
                apiError = errorResponse?.Error;
                apiMessage = errorResponse?.Message;
            }
            catch (JsonException)
            {
                // Fall back to the raw body below.
            }
        }

        var details = errors is { Count: > 0 }
            ? string.Join("; ", errors)
            : !string.IsNullOrWhiteSpace(apiMessage) ? apiMessage
            : !string.IsNullOrWhiteSpace(apiError) ? apiError
            : content;

        var message = $"Maxio API request failed ({(int)statusCode} {statusCode}): {details}";
        return new MaxioApiException(statusCode, message, errors ?? new List<string>());
    }

    private static string Escape(string value) => Uri.EscapeDataString(value ?? string.Empty);
}

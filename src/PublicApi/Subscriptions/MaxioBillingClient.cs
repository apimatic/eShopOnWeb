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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public interface IMaxioBillingClient
{
    Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(string productFamilyHandle, CancellationToken cancellationToken);
    Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken);
    Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomerRequest request, CancellationToken cancellationToken);
    Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken);
    Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken);
    Task<MaxioSubscription> CreateSubscriptionAsync(long customerId, string productHandle, string reference, CancellationToken cancellationToken);
}

public sealed class MaxioBillingClient : IMaxioBillingClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _httpClient;
    private readonly ILogger<MaxioBillingClient> _logger;

    public MaxioBillingClient(HttpClient httpClient, IOptions<MaxioOptions> options, ILogger<MaxioBillingClient> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.Value.ApiKey}:x"));
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(string productFamilyHandle, CancellationToken cancellationToken)
    {
        var family = Uri.EscapeDataString($"handle:{productFamilyHandle}");
        var products = await SendAsync<List<MaxioProductResponse>>(HttpMethod.Get,
            $"product_families/{family}/products.json", null, cancellationToken);
        return (products ?? new List<MaxioProductResponse>())
            .Where(item => item.Product is not null).Select(item => item.Product!).ToArray();
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var result = await SendAsync<MaxioCustomerResponse>(HttpMethod.Get,
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", null, cancellationToken,
            HttpStatusCode.NotFound);
        return result?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomerRequest request, CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioCustomerResponse>(HttpMethod.Post, "customers.json", request, cancellationToken);
        return response?.Customer ?? throw new MaxioApiException(HttpStatusCode.BadGateway, Array.Empty<string>());
    }

    public async Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var result = await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Get,
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", null, cancellationToken,
            HttpStatusCode.NotFound);
        return result?.Subscription;
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        var subscriptions = await SendAsync<List<MaxioSubscriptionResponse>>(HttpMethod.Get,
            $"customers/{customerId}/subscriptions.json", null, cancellationToken);
        return (subscriptions ?? new List<MaxioSubscriptionResponse>())
            .Where(item => item.Subscription is not null).Select(item => item.Subscription!).ToArray();
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(long customerId, string productHandle, string reference, CancellationToken cancellationToken)
    {
        var request = new MaxioCreateSubscriptionRequest
        {
            Subscription = new MaxioCreateSubscription
            {
                CustomerId = customerId,
                ProductHandle = productHandle,
                Reference = reference,
                PaymentCollectionMethod = "remittance"
            }
        };
        var response = await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Post, "subscriptions.json", request, cancellationToken);
        return response?.Subscription ?? throw new MaxioApiException(HttpStatusCode.BadGateway, Array.Empty<string>());
    }

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken cancellationToken,
        HttpStatusCode? allowedStatus = null)
    {
        using var request = new HttpRequestMessage(method, GetRequestUri(path));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: JsonOptions);
        }

        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (allowedStatus == response.StatusCode)
        {
            return default;
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("Maxio API returned HTTP {StatusCode}.", (int)response.StatusCode);
            throw new MaxioApiException(response.StatusCode, MaxioApiException.ParseErrors(content));
        }

        try
        {
            return JsonSerializer.Deserialize<T>(content, JsonOptions);
        }
        catch (JsonException)
        {
            throw new MaxioApiException(HttpStatusCode.BadGateway, Array.Empty<string>());
        }
    }

    private Uri GetRequestUri(string path)
    {
        var baseAddress = _httpClient.BaseAddress!;
        var pathPrefix = baseAddress.AbsolutePath.EndsWith("/", StringComparison.Ordinal)
            ? baseAddress.AbsolutePath
            : baseAddress.AbsolutePath + "/";
        var root = baseAddress.GetLeftPart(UriPartial.Authority);
        return new Uri(root + pathPrefix + path, UriKind.Absolute);
    }
}

internal sealed class MaxioCreateSubscriptionRequest
{
    [System.Text.Json.Serialization.JsonPropertyName("subscription")]
    public required MaxioCreateSubscription Subscription { get; init; }
}

internal sealed class MaxioCreateSubscription
{
    [System.Text.Json.Serialization.JsonPropertyName("product_handle")]
    public required string ProductHandle { get; init; }

    [System.Text.Json.Serialization.JsonPropertyName("customer_id")]
    public long CustomerId { get; init; }

    [System.Text.Json.Serialization.JsonPropertyName("reference")]
    public required string Reference { get; init; }

    [System.Text.Json.Serialization.JsonPropertyName("payment_collection_method")]
    public required string PaymentCollectionMethod { get; init; }
}

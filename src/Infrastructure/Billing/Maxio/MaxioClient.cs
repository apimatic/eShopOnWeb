using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public sealed class MaxioClient : IMaxioClient
{
    private const int PageSize = 200; // per_page maximum declared by the spec
    private const int MaxPages = 50;  // defensive bound for a misbehaving paginated response

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly ILogger<MaxioClient> _logger;

    public MaxioClient(HttpClient httpClient, ILogger<MaxioClient> logger, IOptions<MaxioOptions> options)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        if (string.IsNullOrWhiteSpace(options?.Value.ApiKey))
        {
            throw new InvalidOperationException("Maxio:ApiKey is not configured.");
        }
    }

    public async Task<MaxioSite> ReadSiteAsync(CancellationToken cancellationToken)
    {
        var response = await GetAsync<MaxioSiteResponse>("site.json", allowNotFound: false, cancellationToken);
        return response?.Site ?? throw new MaxioApiException(HttpStatusCode.InternalServerError,
            new[] { "Maxio returned a site response without a site object." });
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await GetAsync<MaxioCustomerResponse>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}",
            allowNotFound: true,
            cancellationToken);

        return response?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomerAttributes attributes, CancellationToken cancellationToken)
    {
        var response = await PostAsync<MaxioCustomerResponse, MaxioCreateCustomerRequest>(
            "customers.json",
            new MaxioCreateCustomerRequest { Customer = attributes },
            cancellationToken);

        return response.Customer ?? throw new MaxioApiException(HttpStatusCode.InternalServerError,
            new[] { "Maxio returned a customer response without a customer object." });
    }

    public async Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await GetAsync<MaxioSubscriptionResponse>(
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}",
            allowNotFound: true,
            cancellationToken);

        return response?.Subscription;
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscriptionAttributes attributes, CancellationToken cancellationToken)
    {
        var response = await PostAsync<MaxioSubscriptionResponse, MaxioCreateSubscriptionRequest>(
            "subscriptions.json",
            new MaxioCreateSubscriptionRequest { Subscription = attributes },
            cancellationToken);

        return response.Subscription ?? throw new MaxioApiException(HttpStatusCode.InternalServerError,
            new[] { "Maxio returned a subscription response without a subscription object." });
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken)
    {
        var responses = await GetAsync<List<MaxioSubscriptionResponse>>(
            $"customers/{customerId}/subscriptions.json",
            allowNotFound: false,
            cancellationToken);

        return (responses ?? new List<MaxioSubscriptionResponse>())
            .Where(item => item.Subscription is not null)
            .Select(item => item.Subscription!)
            .ToList();
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(CancellationToken cancellationToken)
    {
        var products = new List<MaxioProduct>();

        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await GetAsync<List<MaxioProductResponse>>(
                $"products.json?per_page={PageSize}&page={page}",
                allowNotFound: false,
                cancellationToken);

            var items = batch ?? new List<MaxioProductResponse>();
            products.AddRange(items.Where(item => item.Product is not null).Select(item => item.Product!));

            if (items.Count < PageSize)
            {
                break;
            }
        }

        return products;
    }

    public async Task<IReadOnlyList<MaxioPricePoint>> ListProductPricePointsAsync(string productHandle, CancellationToken cancellationToken)
    {
        var handle = Uri.EscapeDataString($"handle:{productHandle}");
        var response = await GetAsync<MaxioPricePointListResponse>(
            $"products/{handle}/price_points.json?per_page={PageSize}",
            allowNotFound: false,
            cancellationToken);

        return response?.PricePoints ?? new List<MaxioPricePoint>();
    }

    private async Task<T?> GetAsync<T>(string path, bool allowNotFound, CancellationToken cancellationToken)
        where T : class
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);

        if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        EnsureSuccess(response.StatusCode, body);

        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        return Deserialize<T>(body);
    }

    private async Task<T> PostAsync<T, TBody>(string path, TBody body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(JsonSerializer.Serialize(body, JsonOptions), Encoding.UTF8, "application/json")
        };
        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);

        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        EnsureSuccess(response.StatusCode, responseBody);

        if (string.IsNullOrWhiteSpace(responseBody))
        {
            throw new MaxioApiException(response.StatusCode, new[] { "Maxio returned an empty response body." });
        }

        return Deserialize<T>(responseBody)
            ?? throw new MaxioApiException(response.StatusCode, new[] { "Maxio returned an empty response body." });
    }

    private static T? Deserialize<T>(string body)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(body, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new MaxioApiException(HttpStatusCode.OK,
                new[] { $"Maxio returned a response that could not be parsed: {ex.Message}" });
        }
    }

    private void EnsureSuccess(HttpStatusCode statusCode, string body)
    {
        if ((int)statusCode >= 200 && (int)statusCode < 300)
        {
            return;
        }

        var errors = MaxioApiException.ParseErrors(body, statusCode);
        _logger.LogWarning("Maxio request failed with status {StatusCode}: {Errors}", statusCode, string.Join(" | ", errors));
        throw new MaxioApiException(statusCode, errors);
    }
}

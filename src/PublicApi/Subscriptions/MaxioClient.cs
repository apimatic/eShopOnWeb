using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Hand-written client for the Maxio Advanced Billing JSON API. All paths,
/// parameters and payload shapes below come from the OpenAPI contract in
/// maxio-spec/maxio/openapi.yaml; no other Maxio surface is used.
/// </summary>
public sealed class MaxioClient : IMaxioClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _httpClient;
    private readonly ILogger<MaxioClient> _logger;

    public MaxioClient(HttpClient httpClient, ILogger<MaxioClient> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsInFamilyAsync(
        string productFamilyIdOrHandle,
        CancellationToken cancellationToken)
    {
        var path = $"/product_families/{Uri.EscapeDataString(productFamilyIdOrHandle)}/products.json?per_page=200";
        var products = await SendAsync<MaxioProductResponse[]>(
            HttpMethod.Get, path, "list products in family", cancellationToken, notFoundAsDefault: true);
        return products?.Where(p => p.Product is not null).Select(p => p.Product!).ToList()
               ?? new List<MaxioProduct>();
    }

    public async Task<IReadOnlyList<MaxioPricePoint>> ListProductPricePointsAsync(
        int productId,
        CancellationToken cancellationToken)
    {
        var path = $"/products/{productId}/price_points.json?per_page=200&currency_prices=true";
        var response = await SendAsync<MaxioPricePointsResponse>(
            HttpMethod.Get, path, "list product price points", cancellationToken, notFoundAsDefault: true);
        return response?.PricePoints ?? new List<MaxioPricePoint>();
    }

    public async Task<MaxioCustomer?> LookupCustomerByReferenceAsync(
        string reference,
        CancellationToken cancellationToken)
    {
        var path = $"/customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var response = await SendAsync<MaxioCustomerResponse>(
            HttpMethod.Get, path, "look up customer by reference", cancellationToken, notFoundAsDefault: true);
        return response?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(
        MaxioCustomerCreate request,
        CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioCustomerResponse>(
            HttpMethod.Post,
            "/customers.json",
            "create customer",
            cancellationToken,
            body: new MaxioCustomerCreateRequest { Customer = request });

        return response?.Customer
               ?? throw new MaxioApiException("create customer", HttpStatusCode.OK, new[] { "Maxio returned no customer." });
    }

    public async Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(
        string reference,
        CancellationToken cancellationToken)
    {
        var path = $"/subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var response = await SendAsync<MaxioSubscriptionResponse>(
            HttpMethod.Get, path, "look up subscription by reference", cancellationToken, notFoundAsDefault: true);
        return response?.Subscription;
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(
        MaxioSubscriptionCreate request,
        CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioSubscriptionResponse>(
            HttpMethod.Post,
            "/subscriptions.json",
            "create subscription",
            cancellationToken,
            body: new MaxioSubscriptionCreateRequest { Subscription = request });

        return response?.Subscription
               ?? throw new MaxioApiException("create subscription", HttpStatusCode.Created, new[] { "Maxio returned no subscription." });
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListSubscriptionsForCustomerAsync(
        int customerId,
        CancellationToken cancellationToken)
    {
        var path = $"/subscriptions.json?customer_id={customerId}&per_page=200";
        var subscriptions = await SendAsync<MaxioSubscriptionResponse[]>(
            HttpMethod.Get, path, "list customer subscriptions", cancellationToken, notFoundAsDefault: true);
        return subscriptions?.Where(s => s.Subscription is not null).Select(s => s.Subscription!).ToList()
               ?? new List<MaxioSubscription>();
    }

    public async Task<MaxioSubscription?> GetSubscriptionAsync(
        int subscriptionId,
        CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioSubscriptionResponse>(
            HttpMethod.Get,
            $"/subscriptions/{subscriptionId}.json",
            "read subscription",
            cancellationToken,
            notFoundAsDefault: true);
        return response?.Subscription;
    }

    private async Task<T?> SendAsync<T>(
        HttpMethod method,
        string path,
        string operation,
        CancellationToken cancellationToken,
        bool notFoundAsDefault = false,
        object? body = null)
        where T : class
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Accept.Clear();
        request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: JsonOptions);
        }

        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var responseBody = response.Content is null
            ? string.Empty
            : await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        _logger.LogDebug("Maxio {Operation}: {Method} {Path} returned {Status}",
            operation, method, path, (int)response.StatusCode);

        if (!response.IsSuccessStatusCode)
        {
            if (notFoundAsDefault && response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            var errors = ParseErrors(responseBody);
            throw new MaxioApiException(operation, response.StatusCode, errors, responseBody);
        }

        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(responseBody, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new MaxioApiException(
                operation,
                response.StatusCode,
                new[] { $"Maxio returned JSON that does not match the OpenAPI contract: {ex.Message}" });
        }
    }

    /// <summary>Handles both documented error shapes: {errors: [..], errors: {field: [..]}} and {error: ".."}.</summary>
    private static IReadOnlyList<string> ParseErrors(string responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return Array.Empty<string>();
        }

        try
        {
            using var document = JsonDocument.Parse(responseBody);
            var errors = new List<string>();
            if (document.RootElement.TryGetProperty("errors", out var errorsElement))
            {
                CollectErrors(errorsElement, errors);
            }
            else if (document.RootElement.TryGetProperty("error", out var errorElement))
            {
                CollectErrors(errorElement, errors);
            }

            return errors;
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }

    private static void CollectErrors(JsonElement element, List<string> errors)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                var value = element.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    errors.Add(value);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    CollectErrors(item, errors);
                }
                break;
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    CollectErrors(property.Value, errors);
                }
                break;
        }
    }
}

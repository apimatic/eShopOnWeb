using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class MaxioClient(HttpClient http, ILogger<MaxioClient> logger)
{
    private const int PageSize = 200;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    internal async Task<MaxioSite> ReadSiteAsync(CancellationToken ct) =>
        (await SendAsync<MaxioSiteEnvelope>(HttpMethod.Get, "read site", "site.json", ct)).Site
        ?? throw BillingException.InvalidResponse();

    internal Task<List<MaxioProductEnvelope>> ListProductsAsync(string familyHandle, CancellationToken ct) =>
        ReadPagesAsync<MaxioProductEnvelope>("list products",
            $"product_families/handle:{Uri.EscapeDataString(familyHandle)}/products.json?include_archived=false", ct);

    internal Task<List<MaxioSubscriptionEnvelope>> ListSubscriptionsAsync(long customerId, CancellationToken ct) =>
        ReadPagesAsync<MaxioSubscriptionEnvelope>("list subscriptions",
            FormattableString.Invariant($"subscriptions.json?customer_id={customerId}"), ct);

    internal Task<MaxioCustomerEnvelope?> FindCustomerAsync(string reference, CancellationToken ct) =>
        FindAsync<MaxioCustomerEnvelope>("find customer", "customers", reference, ct);

    internal Task<MaxioSubscriptionEnvelope?> FindSubscriptionAsync(string reference, CancellationToken ct) =>
        FindAsync<MaxioSubscriptionEnvelope>("find subscription", "subscriptions", reference, ct);

    internal Task<MaxioCustomerEnvelope> CreateCustomerAsync(string reference, string email, CancellationToken ct) =>
        SendAsync<MaxioCustomerEnvelope>(HttpMethod.Post, "create customer", "customers.json", ct,
            new { Customer = new { FirstName = "eShop", LastName = "Shopper", Email = email, Reference = reference } });

    internal Task<MaxioSubscriptionEnvelope> CreateSubscriptionAsync(long customerId, long productId,
        string reference, string token, string collectionMethod, CancellationToken ct) =>
        SendAsync<MaxioSubscriptionEnvelope>(HttpMethod.Post, "create subscription", "subscriptions.json", ct,
            new
            {
                Subscription = new { CustomerId = customerId, ProductId = productId, Reference = reference, PaymentCollectionMethod = collectionMethod },
                UniquenessToken = token
            });

    private async Task<T?> FindAsync<T>(string operation, string resource, string reference, CancellationToken ct)
        where T : class
    {
        try
        {
            return await SendAsync<T>(HttpMethod.Get, operation,
                $"{resource}/lookup.json?reference={Uri.EscapeDataString(reference)}", ct);
        }
        catch (MaxioResponseException ex) when (ex.UpstreamStatus == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<List<T>> ReadPagesAsync<T>(string operation, string path, CancellationToken ct)
    {
        var results = new List<T>();
        for (var page = 1; ; page++)
        {
            var rows = await SendAsync<List<T>>(HttpMethod.Get, operation,
                path + FormattableString.Invariant($"&page={page}&per_page={PageSize}"), ct);
            results.AddRange(rows);
            if (rows.Count < PageSize) return results;
        }
    }

    private async Task<T> SendAsync<T>(HttpMethod method, string operation, string path, CancellationToken ct,
        object? body = null)
    {
        if (http.BaseAddress is null) throw BillingException.Unavailable();
        // Preserve a configured base path, even when the override has no trailing slash.
        var address = http.BaseAddress.AbsoluteUri;
        using var request = new HttpRequestMessage(method, new Uri(address + (address.EndsWith('/') ? "" : "/") + path));
        if (body is not null) request.Content = JsonContent.Create(body, options: Json);

        try
        {
            using var response = await http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode != HttpStatusCode.NotFound || !operation.StartsWith("find ", StringComparison.Ordinal))
                {
                    logger.LogWarning("Maxio operation {Operation} returned HTTP {StatusCode}.", operation, (int)response.StatusCode);
                }
                throw new MaxioResponseException(response.StatusCode);
            }
            return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw BillingException.InvalidResponse();
        }
        catch (HttpRequestException)
        {
            logger.LogWarning("Maxio transport failed during {Operation}.", operation);
            throw BillingException.Unavailable();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Maxio request timed out during {Operation}.", operation);
            throw new BillingException(StatusCodes.Status504GatewayTimeout, "The billing service timed out. Try again later.");
        }
        catch (JsonException)
        {
            logger.LogWarning("Maxio response could not be parsed during {Operation}.", operation);
            throw BillingException.InvalidResponse();
        }
    }
}

internal sealed class MaxioResponseException(HttpStatusCode status) : Exception
{
    public HttpStatusCode UpstreamStatus { get; } = status;
}

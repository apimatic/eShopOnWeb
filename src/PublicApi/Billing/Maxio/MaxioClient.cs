using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing.Maxio;

internal sealed class MaxioClient(HttpClient http, ILogger<MaxioClient> logger)
{
    private const int PageSize = 200;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    public async Task<MaxioSite> ReadSiteAsync(CancellationToken ct) =>
        (await SendAsync<SiteEnvelope>("ReadSite", "site.json", ct))?.Site ?? throw InvalidResponse("ReadSite");

    public IAsyncEnumerable<ProductEnvelope> ListProductsAsync(string familyHandle, CancellationToken ct) =>
        ReadPagesAsync<ProductEnvelope>("ListProducts", $"product_families/handle:{Uri.EscapeDataString(familyHandle)}/products.json?include_archived=true", ct);

    public IAsyncEnumerable<SubscriptionEnvelope> ListSubscriptionsAsync(long customerId, CancellationToken ct) =>
        ReadPagesAsync<SubscriptionEnvelope>("ListSubscriptions", FormattableString.Invariant($"subscriptions.json?customer_id={customerId}"), ct);

    public async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var result = await SendAsync<CustomerEnvelope>("FindCustomer", $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", ct, allowNotFound: true);
        return result is null ? null : result.Customer ?? throw InvalidResponse("FindCustomer");
    }

    public async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken ct)
    {
        var result = await SendAsync<SubscriptionEnvelope>("FindSubscription", $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", ct, allowNotFound: true);
        return result is null ? null : result.Subscription ?? throw InvalidResponse("FindSubscription");
    }

    public async Task<MaxioCustomer?> CreateCustomerAsync(BillingShopper shopper, string reference, CancellationToken ct) =>
        (await SendAsync<CustomerEnvelope>("CreateCustomer", "customers.json", ct, body: new
        {
            customer = new { first_name = shopper.FirstName, last_name = shopper.LastName, email = shopper.Email, reference }
        }))?.Customer;

    public async Task<MaxioSubscription?> CreateSubscriptionAsync(long productId, long customerId, string reference, CancellationToken ct) =>
        (await SendAsync<SubscriptionEnvelope>("CreateSubscription", "subscriptions.json", ct, body: new
        {
            // Use Maxio's invoice/remittance collection, not an automatic signup charge without a card.
            subscription = new { product_id = productId, customer_id = customerId, reference, payment_collection_method = "remittance" }
        }))?.Subscription;

    private async IAsyncEnumerable<T> ReadPagesAsync<T>(string operation, string path,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        for (var page = 1; ; page++)
        {
            var query = $"{path}&per_page={PageSize.ToString(CultureInfo.InvariantCulture)}&page={page.ToString(CultureInfo.InvariantCulture)}";
            var items = await SendAsync<T[]>(operation, query, ct) ?? throw InvalidResponse(operation);
            foreach (var item in items)
            {
                ct.ThrowIfCancellationRequested();
                yield return item;
            }

            if (items.Length == 0)
            {
                yield break;
            }
        }
    }

    private async Task<T?> SendAsync<T>(string operation, string path, CancellationToken ct, bool allowNotFound = false, object? body = null)
        where T : class
    {
        if (http.BaseAddress is null)
        {
            throw new SubscriptionBillingException(BillingFailure.Unavailable);
        }

        using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, path);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: Json);
        }

        try
        {
            using var response = await http.SendAsync(request, ct);
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Maxio {Operation} returned HTTP {Status}.", operation, (int)response.StatusCode);
                if (body is not null && response.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity)
                {
                    // A concurrent write can fail a unique-reference check. The caller reconciles by reference.
                    return null;
                }

                throw new SubscriptionBillingException(response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500
                    ? BillingFailure.Unavailable : BillingFailure.UpstreamFailure);
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw InvalidResponse(operation);
        }
        catch (HttpRequestException)
        {
            logger.LogWarning("Transport error contacting Maxio for {Operation}.", operation);
            throw new SubscriptionBillingException(BillingFailure.Unavailable);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Maxio {Operation} timed out.", operation);
            throw new SubscriptionBillingException(BillingFailure.Unavailable);
        }
        catch (JsonException)
        {
            throw InvalidResponse(operation);
        }
    }

    internal SubscriptionBillingException InvalidResponse(string operation)
    {
        logger.LogWarning("Maxio {Operation} returned an incomplete or unexpected response.", operation);
        return new SubscriptionBillingException(BillingFailure.UpstreamFailure);
    }
}

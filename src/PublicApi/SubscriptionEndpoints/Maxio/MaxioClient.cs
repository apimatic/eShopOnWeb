using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints.Maxio;

internal sealed class MaxioClient(HttpClient http, IOptions<MaxioOptions> options)
{
    public Task<SiteEnvelope?> ReadSiteAsync(CancellationToken ct) =>
        SendAsync<SiteEnvelope>(HttpMethod.Get, "site.json", ct);

    public Task<ProductEnvelope[]?> ListProductsAsync(int page, CancellationToken ct)
    {
        var family = options.Value.ProductFamilyHandle;
        if (string.IsNullOrWhiteSpace(family)) throw MaxioOptions.InvalidConfiguration();
        return SendAsync<ProductEnvelope[]>(HttpMethod.Get,
            $"product_families/handle:{Uri.EscapeDataString(family)}/products.json?page={page}&per_page=200", ct);
    }

    public Task<SubscriptionEnvelope[]?> ListSubscriptionsAsync(long customerId, int page, CancellationToken ct) =>
        SendAsync<SubscriptionEnvelope[]>(HttpMethod.Get,
            $"subscriptions.json?customer_id={customerId}&page={page}&per_page=200", ct);

    public Task<CustomerEnvelope?> FindCustomerAsync(string reference, CancellationToken ct) =>
        SendAsync<CustomerEnvelope>(HttpMethod.Get, $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", ct,
            allowNotFound: true);

    public Task<CustomerEnvelope?> CreateCustomerAsync(string email, string reference, CancellationToken ct) =>
        SendAsync<CustomerEnvelope>(HttpMethod.Post, "customers.json", ct, new
        {
            uniqueness_token = reference,
            customer = new { first_name = "eShopOnWeb", last_name = "Shopper", email, reference }
        });

    public Task<SubscriptionEnvelope?> FindSubscriptionAsync(string reference, CancellationToken ct) =>
        SendAsync<SubscriptionEnvelope>(HttpMethod.Get, $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}",
            ct, allowNotFound: true);

    public Task<SubscriptionEnvelope?> CreateSubscriptionAsync(long customerId, string planHandle, string reference,
        CancellationToken ct) => SendAsync<SubscriptionEnvelope>(HttpMethod.Post, "subscriptions.json", ct, new
        {
            uniqueness_token = reference,
            subscription = new
            {
                customer_id = customerId,
                product_handle = planHandle,
                reference,
                payment_collection_method = "remittance"
            }
        });

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, CancellationToken ct, object? body = null,
        bool allowNotFound = false) where T : class
    {
        var config = options.Value;
        if (string.IsNullOrWhiteSpace(config.ApiKey)) throw MaxioOptions.InvalidConfiguration();

        var baseAddress = config.GetBaseAddress();
        using var request = new HttpRequestMessage(method, baseAddress.AbsoluteUri.TrimEnd('/') + "/" + path);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes(config.ApiKey + ":X")));
        if (body is not null) request.Content = JsonContent.Create(body);

        try
        {
            using var response = await http.SendAsync(request, ct);
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode)
            {
                throw new MaxioHttpException(response.StatusCode);
            }
            return await response.Content.ReadFromJsonAsync<T>(cancellationToken: ct) ??
                throw BillingException.InvalidResponse();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(StatusCodes.Status504GatewayTimeout, "Maxio did not respond in time.");
        }
        catch (HttpRequestException)
        {
            throw new BillingException(StatusCodes.Status502BadGateway, "Maxio could not be reached.");
        }
        catch (JsonException)
        {
            throw BillingException.InvalidResponse();
        }
    }
}

internal sealed class MaxioHttpException(HttpStatusCode statusCode) : Exception
{
    public HttpStatusCode StatusCode { get; } = statusCode;

    public BillingException AsBillingException() => StatusCode == HttpStatusCode.TooManyRequests
        ? new(StatusCodes.Status503ServiceUnavailable, "Maxio is temporarily rate limiting billing requests.", (int)StatusCode)
        : new(StatusCodes.Status502BadGateway, "Maxio could not complete the billing request.", (int)StatusCode);
}

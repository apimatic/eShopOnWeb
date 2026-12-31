using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed class MaxioClient(HttpClient httpClient, IOptions<MaxioOptions> options)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public string ProductFamilyHandle => options.Value.ProductFamilyHandle ?? string.Empty;

    public async Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken) =>
        (await SendAsync<MaxioSiteResponse>(HttpMethod.Get, "site.json", null, cancellationToken)).Site
        ?? throw BillingException.InvalidResponse();

    public Task<MaxioProductResponse[]> ListProductsAsync(int page, int pageSize, CancellationToken cancellationToken) =>
        SendAsync<MaxioProductResponse[]>(HttpMethod.Get,
            $"product_families/handle:{Uri.EscapeDataString(ProductFamilyHandle)}/products.json?page={page}&per_page={pageSize}",
            null, cancellationToken);

    public async Task<MaxioProduct?> FindProductAsync(string handle, CancellationToken cancellationToken) =>
        (await FindAsync<MaxioProductResponse>($"products/handle/{Uri.EscapeDataString(handle)}.json", cancellationToken))?.Product;

    public async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken) =>
        (await FindAsync<MaxioCustomerResponse>($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}",
            cancellationToken))?.Customer;

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomer customer, CancellationToken cancellationToken) =>
        (await SendAsync<MaxioCustomerResponse>(HttpMethod.Post, "customers.json",
            new MaxioCreateCustomerRequest(customer), cancellationToken)).Customer
        ?? throw BillingException.InvalidResponse();

    public async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken) =>
        (await FindAsync<MaxioSubscriptionResponse>($"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}",
            cancellationToken))?.Subscription;

    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscription subscription,
        CancellationToken cancellationToken) =>
        (await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Post, "subscriptions.json",
            new MaxioCreateSubscriptionRequest(subscription), cancellationToken)).Subscription
        ?? throw BillingException.InvalidResponse();

    public Task<MaxioSubscriptionResponse[]> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken) =>
        SendAsync<MaxioSubscriptionResponse[]>(HttpMethod.Get, $"customers/{customerId}/subscriptions.json", null, cancellationToken);

    private async Task<T?> FindAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        try
        {
            return await SendAsync<T>(HttpMethod.Get, path, null, cancellationToken);
        }
        catch (BillingException ex) when (ex.MaxioStatus == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<T> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken cancellationToken)
        where T : class
    {
        var settings = options.Value;
        var baseAddress = settings.GetBaseAddress();
        var separator = baseAddress.AbsoluteUri.EndsWith('/') ? string.Empty : "/";
        using var request = new HttpRequestMessage(method, baseAddress.AbsoluteUri + separator + path);
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{settings.ApiKey}:x"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: JsonOptions);
        }

        try
        {
            using var response = await httpClient.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var status = response.StatusCode switch
                {
                    HttpStatusCode.TooManyRequests => StatusCodes.Status503ServiceUnavailable,
                    HttpStatusCode.RequestTimeout => StatusCodes.Status504GatewayTimeout,
                    _ => StatusCodes.Status502BadGateway
                };
                throw new BillingException(status, "The billing provider could not complete the request.", response.StatusCode);
            }

            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken)
                ?? throw BillingException.InvalidResponse();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new BillingException(StatusCodes.Status504GatewayTimeout, "The billing provider timed out.");
        }
        catch (HttpRequestException)
        {
            throw new BillingException(StatusCodes.Status502BadGateway, "The billing provider could not be reached.");
        }
        catch (JsonException)
        {
            throw BillingException.InvalidResponse();
        }
    }
}

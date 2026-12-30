using System;
using System.Collections.Generic;
using System.Globalization;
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

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed class MaxioClient(HttpClient httpClient, IOptions<MaxioOptions> options)
{
    private const int PageSize = 100;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };
    private readonly MaxioOptions _options = options.Value;

    public async Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken) =>
        (await GetAsync<MaxioSiteResponse>("site.json", cancellationToken)).Site
            ?? throw MaxioException.InvalidResponse();

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(CancellationToken cancellationToken)
    {
        var family = Uri.EscapeDataString(_options.ProductFamilyHandle);
        var products = new List<MaxioProduct>();
        for (var page = 1; ; page++)
        {
            var path = FormattableString.Invariant(
                $"product_families/handle:{family}/products.json?page={page}&per_page={PageSize}");
            var batch = await GetAsync<MaxioProductResponse[]>(path, cancellationToken);
            foreach (var entry in batch)
            {
                products.Add(entry?.Product ?? throw MaxioException.InvalidResponse());
            }

            if (batch.Length < PageSize)
            {
                return products;
            }
        }
    }

    public async Task<MaxioProduct?> FindProductAsync(string handle, CancellationToken cancellationToken) =>
        (await FindAsync<MaxioProductResponse>(
            $"products/handle/{Uri.EscapeDataString(handle)}.json", cancellationToken))?.Product;

    public async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken) =>
        (await FindAsync<MaxioCustomerResponse>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken))?.Customer;

    public async Task<MaxioCustomer> CreateCustomerAsync(string email, string reference, CancellationToken cancellationToken)
    {
        var body = new { Customer = new { FirstName = "eShop", LastName = "Shopper", Email = email, Reference = reference } };
        return (await PostAsync<MaxioCustomerResponse>("customers.json", body, cancellationToken)).Customer
            ?? throw MaxioException.InvalidResponse();
    }

    public async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken) =>
        (await FindAsync<MaxioSubscriptionResponse>(
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken))?.Subscription;

    public async Task<MaxioSubscription> CreateSubscriptionAsync(
        long customerId, string planHandle, string reference, string collectionMethod, CancellationToken cancellationToken)
    {
        var body = new
        {
            Subscription = new
            {
                CustomerId = customerId,
                ProductHandle = planHandle,
                Reference = reference,
                PaymentCollectionMethod = collectionMethod
            }
        };
        return (await PostAsync<MaxioSubscriptionResponse>("subscriptions.json", body, cancellationToken)).Subscription
            ?? throw MaxioException.InvalidResponse();
    }

    public Task<MaxioSubscriptionResponse[]> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken) =>
        GetAsync<MaxioSubscriptionResponse[]>(
            $"customers/{customerId.ToString(CultureInfo.InvariantCulture)}/subscriptions.json", cancellationToken);

    private Task<T> GetAsync<T>(string path, CancellationToken cancellationToken) where T : class =>
        SendAsync<T>(HttpMethod.Get, path, null, cancellationToken);

    private async Task<T?> FindAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        try
        {
            return await GetAsync<T>(path, cancellationToken);
        }
        catch (MaxioException exception) when (exception.ProviderStatus == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private Task<T> PostAsync<T>(string path, object body, CancellationToken cancellationToken) where T : class =>
        SendAsync<T>(HttpMethod.Post, path, body, cancellationToken);

    private async Task<T> SendAsync<T>(
        HttpMethod method, string path, object? body, CancellationToken cancellationToken) where T : class
    {
        var baseAddress = _options.GetBaseAddress();
        using var request = new HttpRequestMessage(method, $"{baseAddress.AbsoluteUri.TrimEnd('/')}/{path}");
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ApiKey}:x"));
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
                throw ResponseError(method, response.StatusCode);
            }

            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken)
                ?? throw MaxioException.InvalidResponse();
        }
        catch (JsonException)
        {
            throw MaxioException.InvalidResponse();
        }
        catch (HttpRequestException)
        {
            throw new MaxioException(StatusCodes.Status503ServiceUnavailable, "Maxio could not be reached.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MaxioException(StatusCodes.Status503ServiceUnavailable, "Maxio did not respond in time.");
        }
    }

    private static MaxioException ResponseError(HttpMethod method, HttpStatusCode statusCode) =>
        statusCode switch
        {
            HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable =>
                new(StatusCodes.Status503ServiceUnavailable, "Maxio is temporarily unavailable.", statusCode),
            HttpStatusCode.UnprocessableEntity when method == HttpMethod.Post =>
                new(StatusCodes.Status422UnprocessableEntity, "Maxio declined the billing request.", statusCode),
            HttpStatusCode.Conflict when method == HttpMethod.Post =>
                new(StatusCodes.Status409Conflict, "Maxio is processing a conflicting billing request.", statusCode),
            _ => new(StatusCodes.Status502BadGateway, "Maxio could not complete the billing request.", statusCode)
        };
}

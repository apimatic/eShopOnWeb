using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed class MaxioClient
{
    private const int PageSize = 200;
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly HttpClient _http;
    private readonly string _productFamilyHandle;

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options)
    {
        _http = http;
        _productFamilyHandle = options.Value.ProductFamilyHandle!;
    }

    public async Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken)
    {
        const string operation = "read site";
        var response = await SendAsync<MaxioSiteResponse>(HttpMethod.Get, "site.json", operation, cancellationToken);
        return response?.Site ?? throw MaxioException.InvalidResponse(operation);
    }

    public async IAsyncEnumerable<MaxioProduct> ListProductsAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        const string operation = "list products";
        var handle = Uri.EscapeDataString(_productFamilyHandle);
        for (var page = 1; ; page++)
        {
            var path = $"product_families/handle:{handle}/products.json?page={page}&per_page={PageSize}";
            var response = await SendAsync<MaxioProductResponse[]>(HttpMethod.Get, path, operation, cancellationToken)
                ?? throw MaxioException.InvalidResponse(operation);
            foreach (var entry in response)
            {
                yield return entry?.Product ?? throw MaxioException.InvalidResponse(operation);
            }

            if (response.Length < PageSize)
            {
                yield break;
            }
        }
    }

    public async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        const string operation = "find customer";
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var response = await SendAsync<MaxioCustomerResponse>(HttpMethod.Get, path, operation, cancellationToken, allowMissing: true);
        return response == null ? null : response.Customer ?? throw MaxioException.InvalidResponse(operation);
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(string reference, string email, CancellationToken cancellationToken)
    {
        const string operation = "create customer";
        // eShopOnWeb accounts contain an email address and do not collect customer names.
        var body = new { Customer = new { Reference = reference, Email = email, FirstName = "eShopOnWeb", LastName = "Shopper" } };
        var response = await SendAsync<MaxioCustomerResponse>(HttpMethod.Post, "customers.json", operation, cancellationToken, body);
        return response?.Customer ?? throw MaxioException.InvalidResponse(operation);
    }

    public async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        const string operation = "find subscription";
        var path = $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var response = await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Get, path, operation, cancellationToken, allowMissing: true);
        return response == null ? null : response.Subscription ?? throw MaxioException.InvalidResponse(operation);
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(long customerId, string planHandle,
        string reference, string collectionMethod, CancellationToken cancellationToken)
    {
        const string operation = "create subscription";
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
        var response = await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Post, "subscriptions.json", operation, cancellationToken, body);
        return response?.Subscription ?? throw MaxioException.InvalidResponse(operation);
    }

    public async Task<MaxioSubscription[]> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        const string operation = "list customer subscriptions";
        var path = $"customers/{customerId}/subscriptions.json";
        var response = await SendAsync<MaxioSubscriptionResponse[]>(HttpMethod.Get, path, operation, cancellationToken)
            ?? throw MaxioException.InvalidResponse(operation);
        return Array.ConvertAll(response, entry => entry?.Subscription ?? throw MaxioException.InvalidResponse(operation));
    }

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, string operation, CancellationToken cancellationToken,
        object? body = null, bool allowMissing = false) where T : class
    {
        // Preserve a path prefix in a base URL override, with or without a trailing slash.
        var address = new Uri($"{_http.BaseAddress!.AbsoluteUri.TrimEnd('/')}/{path}");
        using var request = new HttpRequestMessage(method, address);
        if (body != null)
        {
            request.Content = JsonContent.Create(body, options: Json);
        }

        try
        {
            using var response = await _http.SendAsync(request, cancellationToken);
            if (allowMissing && response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw response.StatusCode switch
                {
                    HttpStatusCode.UnprocessableEntity when method == HttpMethod.Post => MaxioException.Rejected(operation, response.StatusCode),
                    HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable
                        or HttpStatusCode.GatewayTimeout => MaxioException.Unavailable(operation, response.StatusCode),
                    _ => MaxioException.InvalidResponse(operation, response.StatusCode)
                };
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken)
                ?? throw MaxioException.InvalidResponse(operation);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw MaxioException.Unavailable(operation);
        }
        catch (HttpRequestException)
        {
            throw MaxioException.Unavailable(operation);
        }
        catch (JsonException)
        {
            throw MaxioException.InvalidResponse(operation);
        }
    }
}

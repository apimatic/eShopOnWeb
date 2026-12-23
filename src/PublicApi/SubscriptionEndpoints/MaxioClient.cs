using System;
using System.Collections.Generic;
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

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class MaxioClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly HttpClient _httpClient;
    private readonly MaxioOptions _options;

    public MaxioClient(HttpClient httpClient, IOptions<MaxioOptions> options)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _httpClient.BaseAddress = _options.GetBaseAddress();
    }

    public string ProductFamilyHandle => _options.ProductFamilyHandle ?? string.Empty;

    public async Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken)
    {
        const string operation = "read site";
        var response = await SendAsync<MaxioSiteResponse>(HttpMethod.Get, "site.json", operation, cancellationToken);
        return response?.Site ?? throw MaxioException.InvalidResponse(operation);
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(CancellationToken cancellationToken)
    {
        const string operation = "list product family plans";
        const int pageSize = 200;
        var family = Uri.EscapeDataString(ProductFamilyHandle);
        var products = new List<MaxioProduct>();

        for (var page = 1; ; page++)
        {
            var path = $"product_families/handle:{family}/products.json?page={page}&per_page={pageSize}&include_archived=false";
            var response = await SendAsync<MaxioProductResponse[]>(HttpMethod.Get, path, operation, cancellationToken)
                ?? throw MaxioException.InvalidResponse(operation);
            foreach (var item in response)
            {
                products.Add(item?.Product ?? throw MaxioException.InvalidResponse(operation));
            }

            if (response.Length < pageSize)
            {
                return products;
            }
        }
    }

    public async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        const string operation = "look up customer";
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var response = await SendAsync<MaxioCustomerResponse>(HttpMethod.Get, path, operation, cancellationToken,
            allowNotFound: true);
        return response is null ? null : response.Customer ?? throw MaxioException.InvalidResponse(operation);
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(string email, string reference, CancellationToken cancellationToken)
    {
        const string operation = "create customer";
        // Identity stores the shopper's email but has no separate billing name fields.
        var body = new { Customer = new { FirstName = "eShop", LastName = "Shopper", Email = email, Reference = reference } };
        var response = await SendAsync<MaxioCustomerResponse>(HttpMethod.Post, "customers.json", operation, cancellationToken, body);
        return response?.Customer ?? throw MaxioException.InvalidResponse(operation);
    }

    public async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        const string operation = "look up subscription";
        var path = $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var response = await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Get, path, operation, cancellationToken,
            allowNotFound: true);
        return response is null ? null : response.Subscription ?? throw MaxioException.InvalidResponse(operation);
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference,
        string collectionMethod, CancellationToken cancellationToken)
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
        var response = await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Post, "subscriptions.json", operation,
            cancellationToken, body);
        return response?.Subscription ?? throw MaxioException.InvalidResponse(operation);
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken)
    {
        const string operation = "list customer subscriptions";
        var response = await SendAsync<MaxioSubscriptionResponse[]>(HttpMethod.Get, $"customers/{customerId}/subscriptions.json",
            operation, cancellationToken) ?? throw MaxioException.InvalidResponse(operation);
        var subscriptions = new List<MaxioSubscription>(response.Length);
        foreach (var item in response)
        {
            subscriptions.Add(item?.Subscription ?? throw MaxioException.InvalidResponse(operation));
        }

        return subscriptions;
    }

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, string operation, CancellationToken cancellationToken,
        object? body = null, bool allowNotFound = false) where T : class
    {
        if (_httpClient.BaseAddress is null || string.IsNullOrWhiteSpace(_options.ApiKey)
            || string.IsNullOrWhiteSpace(ProductFamilyHandle))
        {
            throw new MaxioException("configure client", StatusCodes.Status503ServiceUnavailable);
        }

        // Keep any path prefix on an explicitly configured base address, with or without a trailing slash.
        using var request = new HttpRequestMessage(method, $"{_httpClient.BaseAddress.AbsoluteUri.TrimEnd('/')}/{path}");
        var credential = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ApiKey}:x"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credential);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: JsonOptions);
        }

        try
        {
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                var status = response.StatusCode switch
                {
                    HttpStatusCode.UnprocessableEntity when method == HttpMethod.Post => StatusCodes.Status422UnprocessableEntity,
                    HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable => StatusCodes.Status503ServiceUnavailable,
                    HttpStatusCode.GatewayTimeout => StatusCodes.Status504GatewayTimeout,
                    _ => StatusCodes.Status502BadGateway
                };
                throw new MaxioException(operation, status, response.StatusCode);
            }

            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken)
                ?? throw MaxioException.InvalidResponse(operation);
        }
        catch (JsonException)
        {
            throw MaxioException.InvalidResponse(operation);
        }
        catch (HttpRequestException)
        {
            throw new MaxioException(operation, StatusCodes.Status502BadGateway);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MaxioException(operation, StatusCodes.Status504GatewayTimeout);
        }
    }
}

internal sealed class MaxioException(string operation, int status, HttpStatusCode? providerStatus = null) : Exception
{
    public string Operation { get; } = operation;
    public int Status { get; } = status;
    public HttpStatusCode? ProviderStatus { get; } = providerStatus;

    public static MaxioException InvalidResponse(string operation) => new(operation, StatusCodes.Status502BadGateway);
}

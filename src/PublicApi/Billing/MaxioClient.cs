using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public sealed class MaxioClient(HttpClient httpClient, IOptions<MaxioSettings> settings, ILogger<MaxioClient> logger)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    internal async Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken) =>
        (await SendAsync<MaxioSiteResponse>(HttpMethod.Get, "site.json", cancellationToken))?.Site
        ?? throw MaxioException.InvalidResponse();

    internal async IAsyncEnumerable<MaxioProduct> ListProductsAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        const int pageSize = 200;
        var family = Uri.EscapeDataString(GetSettings().ProductFamilyHandle!);

        for (var page = 1; ; page++)
        {
            var path = $"product_families/handle:{family}/products.json?page={page}&per_page={pageSize}";
            var products = await SendAsync<MaxioProductResponse[]>(HttpMethod.Get, path, cancellationToken)
                ?? throw MaxioException.InvalidResponse();
            foreach (var item in products)
            {
                yield return item?.Product ?? throw MaxioException.InvalidResponse();
            }

            if (products.Length < pageSize)
            {
                yield break;
            }
        }
    }

    internal async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioCustomerResponse>(HttpMethod.Get,
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken, allowNotFound: true);
        return response is null ? null : response.Customer ?? throw MaxioException.InvalidResponse();
    }

    internal async Task<MaxioCustomer> CreateCustomerAsync(string reference, string accountName, string email,
        CancellationToken cancellationToken) =>
        (await SendAsync<MaxioCustomerResponse>(HttpMethod.Post, "customers.json", cancellationToken,
            new { customer = new { reference, first_name = accountName, last_name = "Customer", email } }))?.Customer
        ?? throw MaxioException.InvalidResponse();

    internal async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Get,
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken, allowNotFound: true);
        return response is null ? null : response.Subscription ?? throw MaxioException.InvalidResponse();
    }

    internal async Task<MaxioSubscription> CreateSubscriptionAsync(string reference, long customerId,
        string productHandle, string collectionMethod, CancellationToken cancellationToken) =>
        (await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Post, "subscriptions.json", cancellationToken,
            new
            {
                subscription = new
                {
                    reference,
                    customer_id = customerId,
                    product_handle = productHandle,
                    payment_collection_method = collectionMethod
                }
            }))?.Subscription ?? throw MaxioException.InvalidResponse();

    internal async Task<MaxioSubscriptionResponse[]> ListSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken) =>
        await SendAsync<MaxioSubscriptionResponse[]>(HttpMethod.Get,
            $"customers/{customerId}/subscriptions.json", cancellationToken) ?? throw MaxioException.InvalidResponse();

    private MaxioSettings GetSettings()
    {
        var options = settings.Value;
        if (string.IsNullOrWhiteSpace(options.ApiKey) || string.IsNullOrWhiteSpace(options.ProductFamilyHandle) ||
            httpClient.BaseAddress is null)
        {
            throw new MaxioException(StatusCodes.Status503ServiceUnavailable, "Subscription billing is not configured.");
        }

        return options;
    }

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, CancellationToken cancellationToken,
        object? body = null, bool allowNotFound = false) where T : class
    {
        var options = GetSettings();
        var address = $"{httpClient.BaseAddress!.OriginalString.TrimEnd('/')}/{path}";
        using var request = new HttpRequestMessage(method, address);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.ApiKey}:x")));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: JsonOptions);
        }

        try
        {
            using var response = await httpClient.SendAsync(request, cancellationToken);
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Maxio returned HTTP {StatusCode} for a billing request", (int)response.StatusCode);
                throw response.StatusCode switch
                {
                    HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity =>
                        new MaxioException(StatusCodes.Status422UnprocessableEntity, "Maxio declined the billing request."),
                    HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable =>
                        new MaxioException(StatusCodes.Status503ServiceUnavailable, "Maxio is temporarily unavailable."),
                    _ => new MaxioException(StatusCodes.Status502BadGateway, "The billing request to Maxio failed.")
                };
            }

            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken)
                ?? throw MaxioException.InvalidResponse();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MaxioException(StatusCodes.Status504GatewayTimeout, "Maxio timed out.");
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning("Maxio billing request failed with {Error}", ex.HttpRequestError);
            throw new MaxioException(StatusCodes.Status502BadGateway, "Maxio could not be reached.");
        }
        catch (JsonException)
        {
            throw MaxioException.InvalidResponse();
        }
    }
}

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
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

internal sealed class MaxioClient(HttpClient httpClient, IOptions<MaxioOptions> options)
{
    private const int ProductsPageSize = 200;
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly MaxioOptions _options = options.Value;

    public async Task<string> GetCurrencyAsync(CancellationToken cancellationToken)
    {
        var response = await GetAsync<MaxioSiteResponse>("site.json", cancellationToken);
        return response.Site?.Currency ?? throw MaxioException.InvalidResponse();
    }

    public async IAsyncEnumerable<MaxioProduct> ListProductsAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var family = Uri.EscapeDataString(_options.ProductFamilyHandle ?? string.Empty);
        for (var page = 1; ; page++)
        {
            var products = await GetAsync<MaxioProductResponse[]>(
                $"product_families/handle:{family}/products.json?page={page}&per_page={ProductsPageSize}", cancellationToken);
            foreach (var product in products)
            {
                yield return product?.Product ?? throw MaxioException.InvalidResponse();
            }

            if (products.Length < ProductsPageSize)
            {
                yield break;
            }
        }
    }

    public async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioCustomerResponse>(HttpMethod.Get,
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken, HttpStatusCode.NotFound);
        return response is null ? null : response.Customer ?? throw MaxioException.InvalidResponse();
    }

    public async Task<MaxioCustomer?> CreateCustomerAsync(string reference, string email, CancellationToken cancellationToken)
    {
        // Identity stores an email address but has no given-name or surname fields.
        var body = new { Customer = new { Reference = reference, Email = email, FirstName = email, LastName = "Customer" } };
        var response = await SendAsync<MaxioCustomerResponse>(
            HttpMethod.Post, "customers.json", cancellationToken, HttpStatusCode.UnprocessableEntity, body);
        return response is null ? null : response.Customer ?? throw MaxioException.InvalidResponse();
    }

    public async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Get,
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken, HttpStatusCode.NotFound);
        return response is null ? null : response.Subscription ?? throw MaxioException.InvalidResponse();
    }

    public async Task<MaxioSubscription?> CreateSubscriptionAsync(
        long customerId, string productHandle, string reference, CancellationToken cancellationToken)
    {
        var body = new
        {
            Subscription = new
            {
                CustomerId = customerId,
                ProductHandle = productHandle,
                Reference = reference,
                PaymentCollectionMethod = "remittance"
            }
        };
        var response = await SendAsync<MaxioSubscriptionResponse>(
            HttpMethod.Post, "subscriptions.json", cancellationToken, HttpStatusCode.UnprocessableEntity, body);
        return response is null ? null : response.Subscription ?? throw MaxioException.InvalidResponse();
    }

    public Task<MaxioSubscriptionResponse[]> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken) =>
        GetAsync<MaxioSubscriptionResponse[]>($"customers/{customerId}/subscriptions.json", cancellationToken);

    private async Task<T> GetAsync<T>(string path, CancellationToken cancellationToken) where T : class =>
        await SendAsync<T>(HttpMethod.Get, path, cancellationToken) ?? throw MaxioException.InvalidResponse();

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, CancellationToken cancellationToken,
        HttpStatusCode? expectedFailure = null, object? body = null) where T : class
    {
        var baseAddress = _options.GetBaseAddress().OriginalString;
        var separator = baseAddress.EndsWith('/') ? string.Empty : "/";
        using var request = new HttpRequestMessage(method, baseAddress + separator + path);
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
            if (response.StatusCode == expectedFailure)
            {
                return null;
            }
            if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout ||
                (int)response.StatusCode >= 500)
            {
                throw MaxioException.Unavailable();
            }
            if (!response.IsSuccessStatusCode)
            {
                throw new MaxioException(StatusCodes.Status502BadGateway,
                    $"The billing provider returned HTTP {(int)response.StatusCode}.");
            }

            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken)
                ?? throw MaxioException.InvalidResponse();
        }
        catch (Exception exception) when (exception is HttpRequestException ||
            (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw MaxioException.Unavailable();
        }
        catch (JsonException)
        {
            throw MaxioException.InvalidResponse();
        }
    }
}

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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public sealed class MaxioClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly HttpClient _http;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioClient> _logger;

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        _http = http;
        _options = options.Value;
        _logger = logger;
        _http.BaseAddress = _options.GetApiBaseAddress();
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ApiKey}:X"));
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    internal async Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken) =>
        (await GetAsync<MaxioSiteResponse>("site.json", cancellationToken)).Site;

    internal async Task<IReadOnlyList<MaxioProduct>> GetProductsAsync(CancellationToken cancellationToken)
    {
        const int pageSize = 200;
        var family = Uri.EscapeDataString(_options.ProductFamilyHandle!);
        var products = new List<MaxioProduct>();
        for (var page = 1; ; page++)
        {
            var batch = await GetAsync<MaxioProductResponse[]>(
                $"product_families/handle:{family}/products.json?include_archived=false&page={page}&per_page={pageSize}",
                cancellationToken);
            foreach (var item in batch)
            {
                products.Add(item.Product);
            }

            if (batch.Length < pageSize)
            {
                return products;
            }
        }
    }

    internal async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken) =>
        (await SendAsync<MaxioCustomerResponse>(HttpMethod.Get,
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}",
            HttpStatusCode.NotFound, cancellationToken))?.Customer;

    internal async Task<MaxioCustomer?> TryCreateCustomerAsync(string reference, string email, CancellationToken cancellationToken) =>
        (await SendAsync<MaxioCustomerResponse>(HttpMethod.Post, "customers.json", HttpStatusCode.UnprocessableEntity,
            cancellationToken, new { Customer = new { Reference = reference, Email = email, FirstName = "eShop", LastName = "Customer" } }))?.Customer;

    internal async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken) =>
        (await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Get,
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}",
            HttpStatusCode.NotFound, cancellationToken))?.Subscription;

    internal async Task<MaxioSubscriptionResponse[]> GetCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken) =>
        await GetAsync<MaxioSubscriptionResponse[]>($"customers/{customerId}/subscriptions.json", cancellationToken);

    internal async Task<MaxioSubscription?> TryCreateSubscriptionAsync(
        long customerId, string planHandle, string reference, string collectionMethod, CancellationToken cancellationToken) =>
        (await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Post, "subscriptions.json", HttpStatusCode.UnprocessableEntity,
            cancellationToken, new
            {
                Subscription = new
                {
                    CustomerId = customerId,
                    ProductHandle = planHandle,
                    Reference = reference,
                    PaymentCollectionMethod = collectionMethod
                }
            }))?.Subscription;

    private async Task<T> GetAsync<T>(string path, CancellationToken cancellationToken) where T : class =>
        (await SendAsync<T>(HttpMethod.Get, path, null, cancellationToken))!;

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, HttpStatusCode? expectedError,
        CancellationToken cancellationToken, object? body = null) where T : class
    {
        // Append resources to the configured base path, including when the override has no trailing slash.
        var baseAddress = _http.BaseAddress!.AbsoluteUri;
        var separator = baseAddress.EndsWith('/') ? "" : "/";
        var uri = new Uri($"{baseAddress}{separator}{path}");
        using var request = new HttpRequestMessage(method, uri);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: Json);
        }

        try
        {
            using var response = await _http.SendAsync(request, cancellationToken);
            if (response.StatusCode == expectedError)
            {
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Maxio {Method} returned HTTP {StatusCode} for {ResponseType}.",
                    method.Method, (int)response.StatusCode, typeof(T).Name);
                if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
                {
                    throw new SubscriptionBillingException(StatusCodes.Status503ServiceUnavailable, "Maxio billing is temporarily unavailable.");
                }

                throw BadGateway();
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken) ?? throw BadGateway();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Maxio {Method} timed out for {ResponseType}.", method.Method, typeof(T).Name);
            throw new SubscriptionBillingException(StatusCodes.Status504GatewayTimeout, "Maxio billing did not respond in time.");
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or NotSupportedException)
        {
            _logger.LogWarning("Maxio {Method} failed for {ResponseType} with {ErrorType}.",
                method.Method, typeof(T).Name, ex.GetType().Name);
            throw BadGateway();
        }
    }

    private static SubscriptionBillingException BadGateway() =>
        new(StatusCodes.Status502BadGateway, "Maxio billing could not complete the request.");
}

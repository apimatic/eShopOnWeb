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
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class MaxioClient(HttpClient http, IOptions<MaxioOptions> options, MaxioRateLimit rateLimit)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    public string ProductFamilyHandle => !string.IsNullOrWhiteSpace(options.Value.ProductFamilyHandle)
        ? options.Value.ProductFamilyHandle
        : throw new MaxioException(HttpStatusCode.ServiceUnavailable);

    public async Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken) =>
        (await ReadAsync<MaxioSiteResponse>("site.json", cancellationToken)).Site;

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(CancellationToken cancellationToken)
    {
        const int pageSize = 200;
        var family = Uri.EscapeDataString(ProductFamilyHandle);
        var products = new List<MaxioProduct>();
        for (var page = 1; ; page++)
        {
            var batch = await ReadAsync<MaxioProductResponse[]>(
                $"product_families/handle:{family}/products.json?page={page}&per_page={pageSize}", cancellationToken);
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

    public async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken) =>
        (await SendAsync<MaxioCustomerResponse>(HttpMethod.Get,
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", null, true, cancellationToken))?.Customer;

    public async Task<MaxioCustomer> CreateCustomerAsync(string reference, string email, CancellationToken cancellationToken) =>
        (await PostAsync<MaxioCustomerResponse>("customers.json", new
        {
            Customer = new { FirstName = "eShop", LastName = "Shopper", Email = email, Reference = reference },
            UniquenessToken = reference
        }, cancellationToken)).Customer;

    public async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken) =>
        (await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Get,
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", null, true, cancellationToken))?.Subscription;

    public async Task<MaxioSubscription> CreateSubscriptionAsync(string reference, long customerId, string productHandle,
        MaxioSite site, CancellationToken cancellationToken) =>
        (await PostAsync<MaxioSubscriptionResponse>("subscriptions.json", new
        {
            Subscription = new
            {
                CustomerId = customerId,
                ProductHandle = productHandle,
                Reference = reference,
                PaymentCollectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice"
            },
            UniquenessToken = reference
        }, cancellationToken)).Subscription;

    public async Task<MaxioSubscription> GetSubscriptionAsync(long id, CancellationToken cancellationToken) =>
        (await ReadAsync<MaxioSubscriptionResponse>($"subscriptions/{id}.json", cancellationToken)).Subscription;

    public Task<MaxioSubscriptionResponse[]> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken) =>
        ReadAsync<MaxioSubscriptionResponse[]>($"customers/{customerId}/subscriptions.json", cancellationToken);

    private async Task<T> ReadAsync<T>(string path, CancellationToken cancellationToken) where T : class =>
        (await SendAsync<T>(HttpMethod.Get, path, null, false, cancellationToken))!;

    private async Task<T> PostAsync<T>(string path, object body, CancellationToken cancellationToken) where T : class =>
        (await SendAsync<T>(HttpMethod.Post, path, body, false, cancellationToken))!;

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, object? body, bool allowNotFound,
        CancellationToken cancellationToken) where T : class
    {
        var settings = options.Value;
        var baseAddress = settings.GetBaseAddress();
        if (baseAddress is null || string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            throw new MaxioException(HttpStatusCode.ServiceUnavailable);
        }

        // A configured path is part of the API base even when it has no trailing slash.
        var apiBase = baseAddress.OriginalString;
        var separator = apiBase.EndsWith('/') ? string.Empty : "/";
        using var request = new HttpRequestMessage(method, $"{apiBase}{separator}{path}");
        var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{settings.ApiKey}:X"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: JsonOptions);
        }

        await rateLimit.Slots.WaitAsync(cancellationToken);
        try
        {
            var resumeAt = rateLimit.ResumeAt;
            if (resumeAt > DateTimeOffset.UtcNow)
            {
                throw new MaxioException(HttpStatusCode.TooManyRequests, resumeAt);
            }

            using var response = await http.SendAsync(request, cancellationToken);
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                var now = DateTimeOffset.UtcNow;
                var retryAfter = response.Headers.RetryAfter;
                rateLimit.PauseUntil(retryAfter?.Date ?? now.Add(retryAfter?.Delta ?? TimeSpan.FromMinutes(2)));
                throw new MaxioException(response.StatusCode, rateLimit.ResumeAt);
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new MaxioException(response.StatusCode);
            }

            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken)
                ?? throw new MaxioException(HttpStatusCode.BadGateway);
        }
        catch (HttpRequestException)
        {
            throw new MaxioException(HttpStatusCode.ServiceUnavailable);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MaxioException(HttpStatusCode.GatewayTimeout);
        }
        catch (JsonException)
        {
            throw new MaxioException(HttpStatusCode.BadGateway);
        }
        finally
        {
            rateLimit.Slots.Release();
        }
    }
}

internal sealed class MaxioException(HttpStatusCode status, DateTimeOffset? retryAfter = null) : Exception
{
    public HttpStatusCode Status { get; } = status;
    public DateTimeOffset? RetryAfter { get; } = retryAfter;

    public bool MightHaveCommitted => Status == HttpStatusCode.Conflict || (int)Status >= 500;
}

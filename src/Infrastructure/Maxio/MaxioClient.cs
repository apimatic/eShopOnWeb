using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioClient(HttpClient http, MaxioRequestLimits limits, ILogger<MaxioClient> logger)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    internal async Task<List<Product>> ListProductsAsync(CancellationToken ct)
    {
        const int pageSize = 200;
        var products = new List<Product>();
        for (var page = 1; ; page++)
        {
            var rows = await SendAsync<ProductResponse[]>($"products.json?page={page}&per_page={pageSize}", ct);
            foreach (var row in rows)
                products.Add(row?.Product ?? throw new MaxioException(MaxioFailure.InvalidResponse));
            if (rows.Length < pageSize) return products;
        }
    }

    internal async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await SendAsync<CustomerResponse>($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", ct);
            return response.Customer ?? throw new MaxioException(MaxioFailure.InvalidResponse);
        }
        catch (MaxioException ex) when (ex.Failure == MaxioFailure.NotFound)
        {
            return null;
        }
    }

    internal async Task<Customer> CreateCustomerAsync(string reference, string email, string token, CancellationToken ct)
    {
        var response = await SendAsync<CustomerResponse>("customers.json", ct, new
        {
            // Identity has no billing name fields. Use a neutral display name rather than parsing an email.
            customer = new { first_name = "eShop", last_name = "Shopper", email, reference },
            uniqueness_token = token
        });
        return response.Customer ?? throw new MaxioException(MaxioFailure.InvalidResponse);
    }

    internal Task<SubscriptionResponse[]> ListSubscriptionsAsync(long customerId, CancellationToken ct) =>
        SendAsync<SubscriptionResponse[]>($"customers/{customerId}/subscriptions.json", ct);

    internal Task<SubscriptionResponse> CreateSubscriptionAsync(long customerId, string handle, string token, CancellationToken ct) =>
        SendAsync<SubscriptionResponse>("subscriptions.json", ct, new
        {
            subscription = new { customer_id = customerId, product_handle = handle, reference = token, payment_collection_method = "remittance" },
            uniqueness_token = token
        });

    private async Task<T> SendAsync<T>(string path, CancellationToken ct, object? body = null) where T : class
    {
        await limits.Requests.WaitAsync(ct);
        try
        {
            if (limits.IsThrottled) throw new MaxioException(MaxioFailure.RateLimited);
            // Append rather than resolve relative to the last segment of an override's path prefix.
            var url = $"{http.BaseAddress!.AbsoluteUri.TrimEnd('/')}/{path}";
            using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, url);
            if (body != null) request.Content = JsonContent.Create(body, options: Json);
            using var response = await http.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.NotFound) throw new MaxioException(MaxioFailure.NotFound);

            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Maxio returned HTTP {Status} for {Method} {Resource}",
                    (int)response.StatusCode, request.Method, path.Split('/', '?')[0]);
                if (response.StatusCode == HttpStatusCode.TooManyRequests) limits.Pause();
                throw new MaxioException(response.StatusCode switch
                {
                    HttpStatusCode.Conflict => MaxioFailure.Conflict,
                    HttpStatusCode.UnprocessableEntity => MaxioFailure.Rejected,
                    HttpStatusCode.TooManyRequests => MaxioFailure.RateLimited,
                    HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout => MaxioFailure.Timeout,
                    >= HttpStatusCode.InternalServerError => MaxioFailure.Unavailable,
                    _ => MaxioFailure.InvalidResponse
                });
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw new MaxioException(MaxioFailure.InvalidResponse);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new MaxioException(MaxioFailure.Timeout);
        }
        catch (HttpRequestException)
        {
            throw new MaxioException(MaxioFailure.Unavailable);
        }
        catch (JsonException)
        {
            throw new MaxioException(MaxioFailure.InvalidResponse);
        }
        finally
        {
            limits.Requests.Release();
        }
    }
}

internal record ProductResponse(Product Product);
internal record Product(string? Handle, string Name, long? PriceInCents, int Interval, string IntervalUnit,
    ProductFamily? ProductFamily, DateTimeOffset? ArchivedAt, bool RequireCreditCard);
internal record ProductFamily(string Handle, DateTimeOffset? ArchivedAt);
internal record CustomerResponse(Customer? Customer);
internal record Customer(long Id, string Reference);
internal record SubscriptionResponse(Subscription Subscription);
internal record Subscription(long Id, Customer Customer, Product? Product, long? ProductPriceInCents,
    string State, DateTimeOffset? NextAssessmentAt, DateTimeOffset? CurrentPeriodEndsAt, string? Currency);

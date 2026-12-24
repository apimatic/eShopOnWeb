using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

// Wire projections of maxio-spec/maxio/components/schemas. Never return provider payloads directly.
internal record ProductFamily(string? Handle, DateTimeOffset? ArchivedAt);
internal record Product(string? Handle, string? Name, long? PriceInCents, int? Interval, string? IntervalUnit,
    ProductFamily? ProductFamily, DateTimeOffset? ArchivedAt, bool RequireCreditCard);
internal record ProductResponse(Product? Product);
internal record Customer(long Id, string? Reference);
internal record CustomerResponse(Customer? Customer);
internal record MaxioSubscription(long Id, Customer? Customer, Product? Product, string? Currency,
    string? State, DateTimeOffset? NextAssessmentAt, long? ProductPriceInCents);
internal record SubscriptionResponse(MaxioSubscription? Subscription);

public sealed class MaxioClient
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly HttpClient _http;
    private readonly ILogger<MaxioClient> _logger;

    public MaxioClient(HttpClient http, ILogger<MaxioClient> logger)
    {
        _http = http;
        _logger = logger;
    }

    internal Task<ProductResponse[]> ListProductsAsync(string family, int page, int perPage, CancellationToken ct) =>
        SendAsync<ProductResponse[]>($"product_families/handle:{Uri.EscapeDataString(family)}/products.json?page={page}&per_page={perPage}", ct);

    internal async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var response = await SendAsync<CustomerResponse>($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", ct, notFound: new CustomerResponse(null));
        return response.Customer;
    }

    internal async Task<Customer> CreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        // Identity has no first/last name fields. Use a neutral display name, not email as an identifier.
        var body = new { customer = new { first_name = "eShop", last_name = "Shopper", email, reference } };
        var response = await SendAsync<CustomerResponse>("customers.json", ct, body);
        return response.Customer ?? throw new BillingException(BillingFailure.InvalidResponse);
    }

    internal Task<SubscriptionResponse[]> ListSubscriptionsAsync(long customerId, CancellationToken ct) =>
        SendAsync<SubscriptionResponse[]>($"customers/{customerId}/subscriptions.json", ct);

    internal Task<SubscriptionResponse> CreateSubscriptionAsync(long customerId, string handle, string reference, CancellationToken ct) =>
        SendAsync<SubscriptionResponse>("subscriptions.json", ct,
            new { subscription = new { customer_id = customerId, product_handle = handle, reference, payment_collection_method = "remittance" } });

    private async Task<T> SendAsync<T>(string path, CancellationToken ct, object? body = null, T? notFound = null) where T : class
    {
        // Preserve an override's path prefix even if the configured base has no trailing slash.
        var uri = _http.BaseAddress!.AbsoluteUri.TrimEnd('/') + "/" + path;
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, uri);
        if (body != null) request.Content = JsonContent.Create(body, options: Json);

        try
        {
            using var response = await _http.SendAsync(request, ct);
            if (notFound != null && response.StatusCode == HttpStatusCode.NotFound)
                return notFound;

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Maxio {Operation} returned {Status}", typeof(T).Name, (int)response.StatusCode);
                // Both customer and subscription 422 errors may contain personal information.
                // Never log or forward their messages, credentials, or request URLs.
                throw new BillingException(response.StatusCode switch
                {
                    HttpStatusCode.UnprocessableEntity when body != null => BillingFailure.Rejected,
                    HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError => BillingFailure.Unavailable,
                    _ => BillingFailure.InvalidResponse
                });
            }

            var result = await response.Content.ReadFromJsonAsync<T>(Json, ct);
            if (result == null || result is CustomerResponse { Customer: null })
                throw new BillingException(BillingFailure.InvalidResponse);
            return result;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(BillingFailure.Timeout);
        }
        catch (HttpRequestException)
        {
            throw new BillingException(BillingFailure.Unavailable);
        }
        catch (JsonException)
        {
            throw new BillingException(BillingFailure.InvalidResponse);
        }
    }
}

using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

// Wire projections of maxio-spec/maxio/components/schemas. Never return customer data
// or provider error messages (which may include personal data) to the shopper.
internal record Family(string? Handle, DateTimeOffset? ArchivedAt);
internal record Product(string? Handle, string? Name, long? PriceInCents, int? Interval, string? IntervalUnit,
    DateTimeOffset? ArchivedAt, bool RequireCreditCard, Family? ProductFamily);
internal record ProductResponse(Product? Product);
internal record Customer(long Id, string? Reference);
internal record CustomerResponse(Customer? Customer);
internal record MaxioSubscription(long Id, Product? Product, Customer? Customer, string? Reference,
    string? Currency, string? State, DateTimeOffset? NextAssessmentAt, DateTimeOffset? CurrentPeriodEndsAt);
internal record SubscriptionResponse(MaxioSubscription? Subscription);

public sealed class MaxioClient(HttpClient http, ILogger<MaxioClient> logger)
{
    internal const int PageSize = 200;
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    internal Task<ProductResponse[]> ProductsAsync(string family, int page, CancellationToken ct) =>
        SendAsync<ProductResponse[]>($"product_families/handle:{Uri.EscapeDataString(family)}/products.json" +
            $"?page={page}&per_page={PageSize}&include_archived=false", ct);

    internal async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var response = await SendAsync<CustomerResponse>($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}",
            ct, allowMissing: true);
        return response == null ? null : VerifyCustomer(response, reference);
    }

    internal async Task<Customer> CreateCustomerAsync(string reference, string email)
    {
        // IdentityUser has no personal name fields; Maxio requires both names.
        var body = new { customer = new { first_name = "eShop", last_name = "Shopper", reference, email } };
        var response = await SendAsync<CustomerResponse>("customers.json", CancellationToken.None, body);
        return VerifyCustomer(response, reference);
    }

    private static Customer VerifyCustomer(CustomerResponse response, string reference) =>
        response.Customer is { Id: > 0 } customer && customer.Reference == reference
            ? customer : throw new BillingException(BillingFailure.InvalidResponse);

    internal Task<SubscriptionResponse[]> SubscriptionsAsync(long customerId, CancellationToken ct) =>
        SendAsync<SubscriptionResponse[]>($"customers/{customerId}/subscriptions.json", ct);

    internal Task<SubscriptionResponse> CreateSubscriptionAsync(long customerId, string handle, string reference) =>
        SendAsync<SubscriptionResponse>("subscriptions.json", CancellationToken.None,
            new
            {
                subscription = new
                {
                    customer_id = customerId,
                    product_handle = handle,
                    reference,
                    // Invoice the balance instead of attempting an immediate card charge.
                    payment_collection_method = "remittance"
                }
            });

    // Never automatically retry writes. Once issued, let them finish under the HTTP
    // timeout even if the browser disconnects, before releasing the enrollment lock.
    private async Task<T> SendAsync<T>(string path, CancellationToken ct, object? body = null, bool allowMissing = false)
        where T : class
    {
        try
        {
            // Uri resolution would drop the final path segment of an override without a trailing slash.
            var root = http.BaseAddress!.AbsoluteUri;
            var url = root.EndsWith('/') ? root + path : root + "/" + path;
            using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, url);
            if (body != null) request.Content = JsonContent.Create(body, options: Json);
            using var response = await http.SendAsync(request, ct);
            if (allowMissing && response.StatusCode == HttpStatusCode.NotFound) return null!;
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Maxio {Method} returned {Status}", request.Method, (int)response.StatusCode);
                // Both Customer-Error-Response and Error-List-Response use 422. Neither
                // their free text nor the shape of errors is a reliable duplicate key.
                throw new BillingException(response.StatusCode switch
                {
                    HttpStatusCode.UnprocessableEntity when body != null => BillingFailure.Rejected,
                    HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable => BillingFailure.Unavailable,
                    _ => BillingFailure.InvalidResponse
                });
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, ct)
                ?? throw new BillingException(BillingFailure.InvalidResponse);
        }
        catch (JsonException) { throw new BillingException(BillingFailure.InvalidResponse); }
        catch (HttpRequestException) { throw new BillingException(BillingFailure.Unavailable); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(BillingFailure.Timeout);
        }
    }
}

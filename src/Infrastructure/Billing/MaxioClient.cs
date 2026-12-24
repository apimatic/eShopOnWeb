using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

// Wire projections of maxio-spec/maxio/components/schemas. Never return the full
// customer or subscription payload (which can include payment data) to the API.
internal record ProductResponse(Product? Product);
internal record ProductFamily(string? Handle, DateTimeOffset? ArchivedAt);
internal record Product(string? Handle, string? Name, long? PriceInCents, int Interval, string? IntervalUnit,
    ProductFamily? ProductFamily, DateTimeOffset? ArchivedAt, bool RequireCreditCard,
    bool RequireBillingAddress, bool RequireShippingAddress);
internal record CustomerResponse(Customer? Customer);
internal record Customer(long Id, string? Reference);
internal record SubscriptionResponse(MaxioSubscription? Subscription);
internal record MaxioSubscription(long Id, Customer? Customer, Product? Product, string? State,
    string? Currency, DateTimeOffset? NextAssessmentAt);

public sealed class MaxioClient
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly HttpClient _http;
    private readonly ILogger<MaxioClient> _logger;
    internal string Family { get; }
    internal const int PageSize = 200;

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        var settings = options.Value;
        _logger = logger;
        _http = http;
        _http.BaseAddress = settings.GetBaseAddress();
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{settings.ApiKey}:x"));
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        Family = settings.ProductFamilyHandle!;
    }

    internal Task<ProductResponse[]> ListProductsAsync(int page, CancellationToken ct) =>
        SendAsync<ProductResponse[]>($"product_families/handle:{Uri.EscapeDataString(Family)}/products.json" +
            $"?page={page}&per_page={PageSize}&include_archived=false", ct);

    internal async Task<Customer?> LookupCustomerAsync(string reference, CancellationToken ct)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var missing = new CustomerResponse(null);
        var result = await SendAsync(path, ct, notFound: missing);
        if (ReferenceEquals(result, missing)) return null;
        return result.Customer ?? throw new BillingException();
    }

    internal Task<CustomerResponse> CreateCustomerAsync(string reference, string email, CancellationToken ct) =>
        // IdentityUser has no first/last name. Use a neutral account label, not a guessed personal name.
        SendAsync<CustomerResponse>("customers.json", ct, new
        {
            customer = new { first_name = "eShop", last_name = "Shopper", email, reference }
        });

    internal Task<SubscriptionResponse[]> ListSubscriptionsAsync(long customerId, CancellationToken ct) =>
        SendAsync<SubscriptionResponse[]>($"customers/{customerId}/subscriptions.json", ct);

    internal Task<SubscriptionResponse> CreateSubscriptionAsync(long customerId, string handle, string reference, CancellationToken ct) =>
        SendAsync<SubscriptionResponse>("subscriptions.json", ct, new
        {
            // A nonzero signup balance cannot be collected automatically without a card.
            subscription = new { customer_id = customerId, product_handle = handle, reference, payment_collection_method = "remittance" }
        });

    private async Task<T> SendAsync<T>(string path, CancellationToken ct, object? body = null, T? notFound = null) where T : class
    {
        // Relative Uri resolution would drop the last segment of an override without a trailing slash.
        var root = _http.BaseAddress!.AbsoluteUri;
        var url = root.EndsWith('/') ? root + path : root + "/" + path;
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, url);
        if (body != null)
        {
            ct.ThrowIfCancellationRequested();
            // After dispatch, wait for the write (bounded by HttpClient.Timeout) even if
            // the shopper disconnects. Otherwise a second click could race it under the lock.
            ct = CancellationToken.None;
            request.Content = JsonContent.Create(body, options: Json);
        }
        try
        {
            using var response = await _http.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.NotFound && notFound != null) return notFound;
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Maxio {Method} for {Resource} returned {Status}", request.Method, typeof(T).Name, (int)response.StatusCode);
                if (response.StatusCode == HttpStatusCode.UnprocessableEntity && body != null)
                {
                    // Customer-Error-Response permits an object or a string array; Error-List-Response
                    // permits an array. Never log or relay the messages, which may contain customer data.
                    var error = await response.Content.ReadFromJsonAsync<JsonElement>(Json, ct);
                    if (error.ValueKind == JsonValueKind.Object && error.TryGetProperty("errors", out var errors) &&
                        (errors.ValueKind == JsonValueKind.Array ||
                         (typeof(T) == typeof(CustomerResponse) && errors.ValueKind == JsonValueKind.Object)))
                        throw new BillingException(BillingFailure.Rejected);
                }
                throw new BillingException(response.StatusCode switch
                {
                    HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable => BillingFailure.Unavailable,
                    _ => BillingFailure.InvalidResponse
                });
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw new BillingException();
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
            throw new BillingException();
        }
    }
}

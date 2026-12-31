using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioClient
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly HttpClient _http;
    private readonly ILogger<MaxioClient> _logger;
    internal string Family { get; }

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        var settings = options.Value;
        _http = http;
        _logger = logger;
        _http.BaseAddress = settings.GetBaseAddress();
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes(settings.ApiKey + ":x")));
        Family = settings.ProductFamilyHandle!;
    }

    internal Task<SiteResponse> SiteAsync(CancellationToken ct) =>
        SendAsync<SiteResponse>("site.json", ct);

    internal Task<ProductResponse[]> ProductsAsync(int page, int size, CancellationToken ct) =>
        SendAsync<ProductResponse[]>($"product_families/handle:{Uri.EscapeDataString(Family)}/products.json" +
            $"?page={page}&per_page={size}&include_archived=false", ct);

    internal async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var result = await SendAsync<CustomerResponse>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", ct, allowNotFound: true);
        return result == null ? null : CheckCustomer(result.Customer, reference);
    }

    internal async Task<Customer> CreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        // Identity has no first/last name fields. Keep names generic instead of guessing from an email.
        var customer = new { first_name = "eShop", last_name = "Shopper", email, reference };
        var result = await SendAsync<CustomerResponse>("customers.json", ct, new { customer });
        return CheckCustomer(result.Customer, reference);
    }

    private static Customer CheckCustomer(Customer? customer, string reference) =>
        customer is { Id: > 0 } && customer.Reference == reference
            ? customer : throw new MaxioException(BillingFailure.InvalidResponse);

    internal Task<SubscriptionResponse[]> SubscriptionsAsync(long customerId, CancellationToken ct) =>
        SendAsync<SubscriptionResponse[]>($"customers/{customerId}/subscriptions.json", ct);

    internal Task<SubscriptionResponse> CreateSubscriptionAsync(long customerId, string handle,
        string reference, CancellationToken ct)
    {
        var subscription = new
        {
            customer_id = customerId,
            product_handle = handle,
            payment_collection_method = "remittance",
            reference
        };
        return SendAsync<SubscriptionResponse>("subscriptions.json", ct, new { subscription });
    }

    private async Task<T> SendAsync<T>(string path, CancellationToken ct, object? body = null,
        bool allowNotFound = false)
    {
        // Preserve an override's path prefix even when it has no trailing slash.
        var url = _http.BaseAddress!.AbsoluteUri.TrimEnd('/') + "/" + path;
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, url);
        if (body != null)
            request.Content = JsonContent.Create(body, options: Json);

        try
        {
            using var response = await _http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
                    return default!;

                _logger.LogWarning("Maxio {Method} returned HTTP {Status}", request.Method, (int)response.StatusCode);
                throw new MaxioException(response.StatusCode switch
                {
                    HttpStatusCode.UnprocessableEntity or HttpStatusCode.Conflict when body != null => BillingFailure.Rejected,
                    HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError => BillingFailure.Unavailable,
                    _ => BillingFailure.InvalidResponse
                });
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, ct)
                ?? throw new MaxioException(BillingFailure.InvalidResponse);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new MaxioException(BillingFailure.Timeout);
        }
        catch (HttpRequestException)
        {
            throw new MaxioException(BillingFailure.Unavailable);
        }
        catch (JsonException)
        {
            throw new MaxioException(BillingFailure.InvalidResponse);
        }
    }

    internal record SiteResponse(Site? Site);
    internal record Site(string? Currency);
    internal record ProductResponse(Product? Product);
    internal record ProductFamily(string? Handle);
    internal record Product(string? Handle, string? Name, long? PriceInCents, int Interval, string? IntervalUnit,
        DateTimeOffset? ArchivedAt, bool RequireCreditCard, ProductFamily? ProductFamily);
    internal record CustomerResponse(Customer? Customer);
    internal record Customer(long Id, string? Reference);
    internal record SubscriptionResponse(SubscriptionData? Subscription);
    internal record SubscriptionData(long Id, Customer? Customer, Product? Product, string? State, string? Currency,
        long? ProductPriceInCents, DateTimeOffset? NextAssessmentAt, DateTimeOffset? CurrentPeriodEndsAt);
}

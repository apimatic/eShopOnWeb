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

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioClient
{
    private static readonly JsonSerializerOptions _json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly HttpClient _http;
    private readonly ILogger<MaxioClient> _logger;
    internal string FamilyHandle { get; }

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        _http = http;
        _logger = logger;
        var settings = options.Value;
        http.BaseAddress = settings.GetBaseAddress();
        FamilyHandle = settings.ProductFamilyHandle!;
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{settings.ApiKey}:x"));
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    internal async Task<string> GetCurrencyAsync(CancellationToken ct)
    {
        var result = await SendAsync<SiteResponse>("site.json", ct);
        return result?.Site?.Currency ?? throw new BillingException(BillingFailure.InvalidResponse);
    }

    internal async Task<ProductResponse[]> GetProductsAsync(int page, int pageSize, CancellationToken ct)
    {
        var path = $"product_families/handle:{Uri.EscapeDataString(FamilyHandle)}/products.json?page={page}&per_page={pageSize}";
        return (await SendAsync<ProductResponse[]>(path, ct))!;
    }

    internal async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var result = await SendAsync<CustomerResponse>($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}",
            ct, allowNotFound: true);
        if (result == null) return null;
        return result.Customer ?? throw new BillingException(BillingFailure.InvalidResponse);
    }

    internal async Task<Customer> CreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        // Identity stores no personal names; Maxio requires both fields.
        var customer = new { reference, email, firstName = "eShop", lastName = "Shopper" };
        var result = await SendAsync<CustomerResponse>("customers.json", ct, new { customer });
        return result?.Customer ?? throw new BillingException(BillingFailure.InvalidResponse);
    }

    internal async Task<SubscriptionResponse[]> GetSubscriptionsAsync(long customerId, CancellationToken ct) =>
        (await SendAsync<SubscriptionResponse[]>($"customers/{customerId}/subscriptions.json", ct))!;

    internal async Task<Subscription> CreateSubscriptionAsync(long customerId, string productHandle, string reference, CancellationToken ct)
    {
        // Automatic collection would attempt a charge at signup without a payment profile.
        var subscription = new { customerId, productHandle, reference, paymentCollectionMethod = "remittance" };
        var result = await SendAsync<SubscriptionResponse>("subscriptions.json", ct, new { subscription });
        return result?.Subscription ?? throw new BillingException(BillingFailure.InvalidResponse);
    }

    private async Task<T?> SendAsync<T>(string path, CancellationToken ct, object? body = null, bool allowNotFound = false)
        where T : class
    {
        // Preserve a configured gateway path even when the override has no trailing slash.
        var address = $"{_http.BaseAddress!.AbsoluteUri.TrimEnd('/')}/{path}";
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, address);
        if (body != null) request.Content = JsonContent.Create(body, options: _json);

        try
        {
            using var response = await _http.SendAsync(request, ct);
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode)
            {
                // Do not include the URI, body, or headers in logs or shopper-facing errors.
                _logger.LogWarning("Maxio {Method} for {Resource} returned {Status}", request.Method, typeof(T).Name, (int)response.StatusCode);
                throw new BillingException(response.StatusCode switch
                {
                    HttpStatusCode.UnprocessableEntity or HttpStatusCode.Conflict when body != null => BillingFailure.Rejected,
                    HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout or >= HttpStatusCode.InternalServerError => BillingFailure.Unavailable,
                    _ => BillingFailure.InvalidResponse
                });
            }

            return await response.Content.ReadFromJsonAsync<T>(_json, ct) ?? throw new BillingException(BillingFailure.InvalidResponse);
        }
        catch (JsonException)
        {
            throw new BillingException(BillingFailure.InvalidResponse);
        }
        catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw new BillingException(BillingFailure.Unavailable);
        }
    }
}

internal record SiteResponse(Site? Site);
internal record Site(string? Currency);
internal record CustomerResponse(Customer? Customer);
internal record Customer(long Id, string? Reference);
internal record ProductResponse(Product? Product);
internal record ProductFamily(string? Handle);
internal record Product(string? Handle, string? Name, long? PriceInCents, int Interval, string? IntervalUnit,
    ProductFamily? ProductFamily, DateTimeOffset? ArchivedAt, bool RequireCreditCard, bool RequireShippingAddress);
internal record SubscriptionResponse(Subscription? Subscription);
internal record Subscription(long Id, Customer? Customer, Product? Product, string? State, string? Currency,
    long? ProductPriceInCents, DateTimeOffset? NextAssessmentAt, DateTimeOffset? CurrentPeriodEndsAt,
    string? PaymentCollectionMethod);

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

public sealed class MaxioClient
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };
    private readonly HttpClient _http;
    private readonly ILogger<MaxioClient> _logger;
    internal string FamilyHandle { get; }

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> settings, ILogger<MaxioClient> logger)
    {
        var options = settings.Value;
        _http = http;
        _logger = logger;
        _http.BaseAddress = options.GetBaseAddress();
        FamilyHandle = options.ProductFamilyHandle!;
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var credentials = Encoding.UTF8.GetBytes($"{options.ApiKey}:x");
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(credentials));
    }

    internal async Task<Customer?> FindCustomerAsync(string reference, CancellationToken token)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var response = await SendAsync<CustomerResponse>(path, null, token, allowMissing: true);
        return response == null ? null : ValidateCustomer(response.Customer, reference);
    }

    internal async Task<Customer> CreateCustomerAsync(string reference, string email, CancellationToken token)
    {
        // Identity only stores email and username. Use a neutral label for the two required name fields.
        var body = new { customer = new { first_name = "eShop", last_name = "Shopper", email, reference } };
        var response = await SendAsync<CustomerResponse>("customers.json", body, token);
        return ValidateCustomer(response!.Customer, reference);
    }

    private static Customer ValidateCustomer(Customer? customer, string reference) =>
        customer is { Id: > 0 } && customer.Reference == reference
            ? customer : throw new BillingException(BillingFailure.InvalidResponse);

    internal async Task<Site> ReadSiteAsync(CancellationToken token)
    {
        var response = await SendAsync<SiteResponse>("site.json", null, token);
        return response!.Site is { Currency.Length: > 0 } site
            ? site : throw new BillingException(BillingFailure.InvalidResponse);
    }

    internal const int PageSize = 200;

    internal async Task<ProductResponse[]> ListProductsAsync(int page, CancellationToken token)
    {
        var path = $"product_families/handle:{Uri.EscapeDataString(FamilyHandle)}/products.json" +
                   $"?page={page}&per_page={PageSize}&include_archived=false";
        return (await SendAsync<ProductResponse[]>(path, null, token))!;
    }

    internal async Task<SubscriptionResponse[]> ListSubscriptionsAsync(long customerId, CancellationToken token) =>
        (await SendAsync<SubscriptionResponse[]>($"customers/{customerId}/subscriptions.json", null, token))!;

    internal async Task<SubscriptionResponse> CreateSubscriptionAsync(long customerId, string handle,
        string reference, Site site, CancellationToken token)
    {
        var body = new
        {
            subscription = new
            {
                customer_id = customerId,
                product_handle = handle,
                reference,
                payment_collection_method = site.RelationshipInvoicingEnabled ? "remittance" : "invoice"
            }
        };
        return (await SendAsync<SubscriptionResponse>("subscriptions.json", body, token))!;
    }

    private async Task<T?> SendAsync<T>(string path, object? body, CancellationToken token,
        bool allowMissing = false) where T : class
    {
        // Preserve a proxy's path prefix even if the configured URL has no trailing slash.
        var baseUrl = _http.BaseAddress!.AbsoluteUri;
        var url = baseUrl.EndsWith('/') ? baseUrl + path : baseUrl + "/" + path;
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, url);
        if (body != null)
        {
            request.Content = JsonContent.Create(body, options: Json);
        }

        try
        {
            using var response = await _http.SendAsync(request, token);
            if (allowMissing && response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Maxio {Method} returned HTTP {Status}", request.Method, (int)response.StatusCode);
                throw new BillingException(response.StatusCode switch
                {
                    HttpStatusCode.UnprocessableEntity or HttpStatusCode.Conflict when body != null => BillingFailure.Rejected,
                    HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable => BillingFailure.Unavailable,
                    HttpStatusCode.GatewayTimeout or HttpStatusCode.RequestTimeout => BillingFailure.Timeout,
                    _ => BillingFailure.InvalidResponse
                });
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, token)
                ?? throw new BillingException(BillingFailure.InvalidResponse);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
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

    private record CustomerResponse(Customer Customer);
    private record SiteResponse(Site Site);
    internal record Site(string Currency, bool RelationshipInvoicingEnabled);
    internal record Customer(long Id, string Reference);
    internal record ProductResponse(Product Product);
    internal record ProductFamily(string Handle);
    internal record Product(string Handle, string Name, long? PriceInCents, int Interval, string IntervalUnit,
        ProductFamily ProductFamily, DateTimeOffset? ArchivedAt, bool RequireCreditCard);
    internal record SubscriptionResponse(Subscription Subscription);
    internal record Subscription(long Id, Customer Customer, Product? Product, long? ProductPriceInCents,
        string Currency, string State, DateTimeOffset? NextAssessmentAt, string Reference);
}

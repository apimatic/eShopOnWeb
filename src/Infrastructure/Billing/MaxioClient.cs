using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioException(HttpStatusCode? status = null) : Exception("Billing request failed.")
{
    public HttpStatusCode? Status { get; } = status;
}

public sealed class MaxioClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly HttpClient _http;
    internal string Family { get; }

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options)
    {
        var settings = options.Value;
        _http = http;
        _http.BaseAddress = string.IsNullOrWhiteSpace(settings.ApiKey) ? null : settings.GetBaseAddress();
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes(settings.ApiKey + ":x")));
        Family = settings.ProductFamilyHandle ?? "";
    }

    internal async Task<string> GetCurrencyAsync(CancellationToken ct)
    {
        var site = (await SendAsync<SiteResponse>("site.json", ct)).Site;
        return !string.IsNullOrWhiteSpace(site?.Currency) ? site.Currency : throw new MaxioException();
    }

    internal Task<ProductResponse[]> GetProductsAsync(int page, int size, CancellationToken ct) =>
        SendAsync<ProductResponse[]>($"product_families/handle:{Uri.EscapeDataString(Family)}/products.json" +
            $"?page={page}&per_page={size}&include_archived=false", ct);

    internal async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            return (await SendAsync<CustomerResponse>(
                $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", ct)).Customer
                ?? throw new MaxioException();
        }
        catch (MaxioException e) when (e.Status == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    internal async Task<Customer> CreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        // Identity stores email but has no given/family name fields. Maxio requires both.
        var customer = new { reference, email, first_name = "eShop", last_name = "Shopper" };
        return (await SendAsync<CustomerResponse>("customers.json", ct, new { customer })).Customer
            ?? throw new MaxioException();
    }

    internal Task<SubscriptionResponse[]> GetSubscriptionsAsync(long customerId, CancellationToken ct) =>
        SendAsync<SubscriptionResponse[]>($"customers/{customerId}/subscriptions.json", ct);

    internal Task<SubscriptionResponse> CreateSubscriptionAsync(long customerId, string handle,
        string reference, CancellationToken ct)
    {
        // A paid plan can allow card-free signup and still default to immediate collection.
        var subscription = new
        {
            customer_id = customerId,
            product_handle = handle,
            reference,
            payment_collection_method = "remittance"
        };
        return SendAsync<SubscriptionResponse>("subscriptions.json", ct, new { subscription });
    }

    private async Task<T> SendAsync<T>(string path, CancellationToken ct, object? body = null)
    {
        if (_http.BaseAddress == null || string.IsNullOrWhiteSpace(Family))
        {
            throw new MaxioException(HttpStatusCode.ServiceUnavailable);
        }
        // Preserve a configured proxy path even when BaseUrl has no trailing slash.
        var url = _http.BaseAddress.AbsoluteUri.TrimEnd('/') + "/" + path;
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, url);
        if (body != null)
        {
            request.Content = JsonContent.Create(body, options: Json);
        }

        using var response = await _http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            // Maxio error bodies can contain personal and payment data.
            throw new MaxioException(response.StatusCode);
        }
        return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw new MaxioException();
    }

    private record SiteResponse(Site? Site);
    private record Site(string? Currency);
    private record CustomerResponse(Customer? Customer);
    internal record Customer(long Id, string? Reference);
    internal record ProductResponse(Product? Product);
    internal record FamilyInfo(string? Handle, DateTimeOffset? ArchivedAt);
    internal record Product(string? Handle, string? Name, long? PriceInCents, int Interval, string? IntervalUnit,
        DateTimeOffset? ArchivedAt, bool? RequireCreditCard, FamilyInfo? ProductFamily);
    internal record SubscriptionResponse(SubscriptionData? Subscription);
    internal record SubscriptionData(long Id, Customer? Customer, Product? Product, long? ProductPriceInCents,
        string? Currency, string? State, DateTimeOffset? NextAssessmentAt);
}

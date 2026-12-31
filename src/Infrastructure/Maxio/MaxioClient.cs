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

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioClient(HttpClient http, IOptions<MaxioOptions> options)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly MaxioOptions _options = options.Value;

    internal async Task<string> GetCurrencyAsync(CancellationToken ct)
    {
        var result = await SendAsync<SiteResponse>("site.json", ct);
        return result.Site?.Currency ?? throw new JsonException();
    }

    internal async Task<List<Product>> GetProductsAsync(CancellationToken ct)
    {
        const int pageSize = 200;
        var family = Uri.EscapeDataString(_options.ProductFamilyHandle ?? "");
        var products = new List<Product>();
        for (var page = 1; ; page++)
        {
            var path = $"product_families/handle:{family}/products.json?page={page}&per_page={pageSize}";
            var results = await SendAsync<ProductResponse[]>(path, ct);
            foreach (var item in results)
            {
                var product = item?.Product ?? throw new JsonException();
                if (InFamily(product) && product.ArchivedAt == null && product.RequireCreditCard == false &&
                    !string.IsNullOrWhiteSpace(product.Handle))
                {
                    products.Add(product);
                }
            }

            if (results.Length < pageSize)
            {
                return products;
            }
        }
    }

    internal bool InFamily(Product product)
    {
        // An incomplete response must not be mistaken for an absent enrollment.
        if (string.IsNullOrWhiteSpace(product.ProductFamily?.Handle))
        {
            throw new JsonException();
        }
        return product.ProductFamily.Handle == _options.ProductFamilyHandle;
    }

    internal async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var result = await SendAsync<CustomerResponse>(
                $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", ct);
            return VerifyCustomer(result, reference);
        }
        catch (MaxioException ex) when (ex.Status == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    internal async Task<Customer> CreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        // Identity stores no personal names. Supply a neutral display name for the required fields.
        var result = await SendAsync<CustomerResponse>("customers.json", ct, new
        {
            customer = new { reference, email, first_name = "eShop", last_name = "Shopper" }
        });
        return VerifyCustomer(result, reference);
    }

    private static Customer VerifyCustomer(CustomerResponse result, string reference) =>
        result.Customer is { Id: > 0 } customer && customer.Reference == reference
            ? customer : throw new JsonException();

    internal Task<SubscriptionResponse[]> GetSubscriptionsAsync(long customerId, CancellationToken ct) =>
        SendAsync<SubscriptionResponse[]>($"customers/{customerId}/subscriptions.json", ct);

    internal Task<SubscriptionResponse> CreateSubscriptionAsync(long customerId, string handle,
        string reference, CancellationToken ct) =>
        SendAsync<SubscriptionResponse>("subscriptions.json", ct, new
        {
            subscription = new
            {
                customer_id = customerId,
                product_handle = handle,
                reference,
                payment_collection_method = "remittance"
            }
        });

    private async Task<T> SendAsync<T>(string path, CancellationToken ct, object? body = null)
    {
        // Keep any path prefix supplied by the host, including when the override has no trailing slash.
        var address = _options.GetBaseAddress().OriginalString;
        var url = address.EndsWith('/') ? address + path : address + "/" + path;
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ApiKey}:x")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body != null)
        {
            request.Content = JsonContent.Create(body, options: Json);
        }

        using var response = await http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            // Provider errors can contain customer details. Never forward the body.
            throw new MaxioException(response.StatusCode);
        }

        return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw new JsonException();
    }

    private record SiteResponse(Site? Site);
    private record Site(string? Currency);
    private record ProductResponse(Product? Product);
    private record CustomerResponse(Customer? Customer);
    internal record Customer(long Id, string? Reference);
    internal record Family(string? Handle);
    internal record Product(string? Handle, string? Name, long? PriceInCents, int? Interval,
        string? IntervalUnit, Family? ProductFamily, DateTimeOffset? ArchivedAt, bool? RequireCreditCard);
    internal record SubscriptionResponse(SubscriptionData? Subscription);
    internal record SubscriptionData(long Id, string? State, DateTimeOffset? NextAssessmentAt,
        long? ProductPriceInCents, string? Currency, Product? Product, Customer? Customer);
}

public sealed class MaxioException(HttpStatusCode status) : Exception
{
    public HttpStatusCode Status { get; } = status;
    public bool IsConflict => Status is HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity;
}

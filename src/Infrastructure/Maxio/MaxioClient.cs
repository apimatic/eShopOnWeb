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

public sealed class MaxioClient
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly HttpClient _http;
    internal string FamilyHandle { get; }

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> settings)
    {
        var options = settings.Value;
        _http = http;
        _http.BaseAddress = options.GetBaseAddress();
        FamilyHandle = options.ProductFamilyHandle!;
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.ApiKey}:x"));
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    internal async Task<Site> ReadSiteAsync(CancellationToken ct)
    {
        var result = await SendAsync<SiteResponse>("site.json", ct);
        return result.Site ?? throw new MaxioException();
    }

    internal async Task<List<Product>> ListProductsAsync(CancellationToken ct)
    {
        const int pageSize = 200;
        var path = $"product_families/handle:{Uri.EscapeDataString(FamilyHandle)}/products.json";
        var products = new List<Product>();
        for (int page = 1; ; page++)
        {
            var rows = await SendAsync<ProductResponse[]>(
                $"{path}?page={page}&per_page={pageSize}&include_archived=false", ct);
            foreach (var row in rows)
            {
                var product = row?.Product ?? throw new MaxioException();
                if (product.ProductFamily?.Handle == FamilyHandle && product.ArchivedAt == null &&
                    !string.IsNullOrWhiteSpace(product.Handle) && product.RequireCreditCard == false)
                    products.Add(product);
            }

            if (rows.Length < pageSize)
                return products;
        }
    }

    internal async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var result = await SendAsync<CustomerResponse>(
                $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", ct);
            return CheckCustomer(result.Customer, reference);
        }
        catch (MaxioException e) when (e.UpstreamStatus == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    internal async Task<Customer> CreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        // Identity has no given name or surname. Use a generic display name for these required fields.
        var customer = new { first_name = "eShop", last_name = "Shopper", email, reference };
        var result = await SendAsync<CustomerResponse>("customers.json", ct, new { customer });
        return CheckCustomer(result.Customer, reference);
    }

    private static Customer CheckCustomer(Customer? customer, string reference) =>
        customer is { Id: > 0 } && customer.Reference == reference ? customer : throw new MaxioException();

    internal Task<SubscriptionResponse[]> ListSubscriptionsAsync(long customerId, CancellationToken ct) =>
        SendAsync<SubscriptionResponse[]>($"customers/{customerId}/subscriptions.json", ct);

    internal async Task<Subscription> ReadSubscriptionAsync(long id, CancellationToken ct)
    {
        var result = await SendAsync<SubscriptionResponse>($"subscriptions/{id}.json", ct);
        return result.Subscription ?? throw new MaxioException();
    }

    internal async Task<Subscription> CreateSubscriptionAsync(long customerId, string handle,
        string reference, string collectionMethod, CancellationToken ct)
    {
        var subscription = new
        {
            customer_id = customerId,
            product_handle = handle,
            reference,
            payment_collection_method = collectionMethod
        };
        var result = await SendAsync<SubscriptionResponse>("subscriptions.json", ct, new { subscription });
        return result.Subscription ?? throw new MaxioException();
    }

    private async Task<T> SendAsync<T>(string path, CancellationToken ct, object? body = null)
    {
        // Retain any path prefix supplied by a gateway, with or without a trailing slash.
        var url = $"{_http.BaseAddress!.AbsoluteUri.TrimEnd('/')}/{path}";
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, url);
        if (body != null)
            request.Content = JsonContent.Create(body, options: Json);

        try
        {
            using var response = await _http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
                throw new MaxioException(response.StatusCode);

            return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw new MaxioException();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new MaxioException(HttpStatusCode.GatewayTimeout);
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or System.IO.IOException)
        {
            throw new MaxioException();
        }
    }

    private record SiteResponse(Site? Site);
    private record ProductResponse(Product? Product);
    private record CustomerResponse(Customer? Customer);
    internal record SubscriptionResponse(Subscription? Subscription);

    internal record Site(string Currency, bool? RelationshipInvoicingEnabled);
    internal record Family(string Handle);
    internal record Product(string Handle, string Name, long? PriceInCents, int Interval, string IntervalUnit,
        Family? ProductFamily, DateTimeOffset? ArchivedAt, bool? RequireCreditCard);
    internal record Customer(long Id, string Reference);
    internal record Subscription(long Id, string Reference, Customer? Customer, Product? Product,
        long? ProductPriceInCents, string Currency, string State, DateTimeOffset? NextAssessmentAt);
}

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

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioOptions
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }
}

public sealed class MaxioException : Exception
{
    public HttpStatusCode StatusCode { get; }
    public MaxioException(HttpStatusCode statusCode) : base("Maxio request failed.") => StatusCode = statusCode;
}

public sealed class MaxioClient
{
    private readonly HttpClient _http;
    private readonly MaxioOptions _options;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options)
    {
        _http = http;
        _options = options.Value;
        if (string.IsNullOrWhiteSpace(_options.ApiKey) || string.IsNullOrWhiteSpace(_options.ProductFamilyHandle) ||
            (string.IsNullOrWhiteSpace(_options.BaseUrl) && string.IsNullOrWhiteSpace(_options.Subdomain)))
            throw new InvalidOperationException("Maxio configuration is incomplete.");
        if (string.IsNullOrWhiteSpace(_options.BaseUrl) &&
            !System.Text.RegularExpressions.Regex.IsMatch(_options.Subdomain!, "^[a-zA-Z0-9-]+$"))
            throw new InvalidOperationException("Invalid Maxio subdomain.");
        var address = string.IsNullOrWhiteSpace(_options.BaseUrl) ? $"https://{_options.Subdomain}.chargify.com" : _options.BaseUrl;
        _http.BaseAddress = new Uri(address!.TrimEnd('/') + "/", UriKind.Absolute);
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ApiKey}:x")));
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    private async Task<T?> Send<T>(HttpMethod method, string path, object? body, bool allowNotFound, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body != null) request.Content = JsonContent.Create(body, options: Json);
        using var response = await _http.SendAsync(request, ct);
        if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound) return default;
        if (!response.IsSuccessStatusCode) throw new MaxioException(response.StatusCode);
        return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw new InvalidOperationException("Invalid Maxio response.");
    }

    public async Task<List<Product>> Plans(CancellationToken ct)
    {
        var products = new List<Product>();
        for (var page = 1; ; page++)
        {
            var path = $"product_families/handle:{Uri.EscapeDataString(_options.ProductFamilyHandle!)}/products.json?page={page}&per_page=200";
            var batch = await Send<List<ProductEnvelope>>(HttpMethod.Get, path, null, false, ct) ?? throw new InvalidOperationException("Invalid Maxio response.");
            foreach (var item in batch) if (item.Product.ArchivedAt == null) products.Add(item.Product);
            if (batch.Count < 200) return products;
        }
    }

    public async Task<string?> SiteCurrency(CancellationToken ct) =>
        (await Send<SiteEnvelope>(HttpMethod.Get, "site.json", null, false, ct))!.Site.Currency;

    public async Task<Customer?> Customer(string reference, CancellationToken ct) =>
        (await Send<CustomerEnvelope>(HttpMethod.Get, $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", null, true, ct))?.Customer;

    public async Task<Customer> CreateCustomer(string reference, string email, CancellationToken ct) =>
        (await Send<CustomerEnvelope>(HttpMethod.Post, "customers.json", new { customer = new { first_name = email, last_name = "Customer", email, reference } }, false, ct))!.Customer;

    public async Task<Subscription?> Subscription(string reference, CancellationToken ct) =>
        (await Send<SubscriptionEnvelope>(HttpMethod.Get, $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", null, true, ct))?.Subscription;

    public async Task<Subscription> CreateSubscription(string reference, string customerReference, string handle, CancellationToken ct) =>
        (await Send<SubscriptionEnvelope>(HttpMethod.Post, "subscriptions.json", new { subscription = new { reference, customer_reference = customerReference, product_handle = handle, payment_collection_method = "remittance" } }, false, ct))!.Subscription;

    public async Task<List<Subscription>> CustomerSubscriptions(long id, CancellationToken ct)
    {
        var result = await Send<List<SubscriptionEnvelope>>(HttpMethod.Get, $"customers/{id}/subscriptions.json", null, false, ct);
        return result!.ConvertAll(x => x.Subscription);
    }
}

public sealed class ProductEnvelope { public Product Product { get; set; } = null!; }
public sealed class SiteEnvelope { public Site Site { get; set; } = null!; }
public sealed class Site { public string? Currency { get; set; } }
public sealed class CustomerEnvelope { public Customer Customer { get; set; } = null!; }
public sealed class SubscriptionEnvelope { public Subscription Subscription { get; set; } = null!; }
public sealed class Product
{
    public string? Name { get; set; }
    public string? Handle { get; set; }
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public int Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public DateTimeOffset? ArchivedAt { get; set; }
}
public sealed class Customer { public long Id { get; set; } public string? Reference { get; set; } }
public sealed class Subscription
{
    public long Id { get; set; }
    public string? Reference { get; set; }
    public string? State { get; set; }
    public long ProductPriceInCents { get; set; }
    public long BalanceInCents { get; set; }
    public string? PaymentCollectionMethod { get; set; }
    public string? Currency { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? NextAssessmentAt { get; set; }
    public Product? Product { get; set; }
    public Customer? Customer { get; set; }
}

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
    public string ApiKey { get; set; } = "";
    public string Subdomain { get; set; } = "";
    public string ProductFamilyHandle { get; set; } = "";
    public string? BaseUrl { get; set; }
}

public sealed class MaxioException : Exception
{
    public HttpStatusCode? StatusCode { get; }
    public MaxioException(HttpStatusCode? statusCode = null) : base("The billing service could not complete the request.") => StatusCode = statusCode;
}

public sealed class MaxioClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly HttpClient _http;
    private readonly string _baseUrl;
    public string Family { get; }
    public string SiteKey => _baseUrl;

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options)
    {
        var settings = options.Value;
        if (string.IsNullOrWhiteSpace(settings.ApiKey) || string.IsNullOrWhiteSpace(settings.ProductFamilyHandle))
            throw new InvalidOperationException("Maxio:ApiKey and Maxio:ProductFamilyHandle must be configured.");
        if (string.IsNullOrWhiteSpace(settings.BaseUrl) && (string.IsNullOrWhiteSpace(settings.Subdomain) || !System.Text.RegularExpressions.Regex.IsMatch(settings.Subdomain, "^[a-zA-Z0-9-]+$")))
            throw new InvalidOperationException("Maxio:Subdomain must be configured as a site subdomain.");
        _baseUrl = (string.IsNullOrWhiteSpace(settings.BaseUrl) ? $"https://{settings.Subdomain}.chargify.com" : settings.BaseUrl).TrimEnd('/');
        if (!Uri.TryCreate(_baseUrl, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && !uri.IsLoopback) || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment) || _baseUrl.Length > 255)
            throw new InvalidOperationException("Maxio:BaseUrl must be an HTTPS API base URL.");
        Family = settings.ProductFamilyHandle;
        _http = http;
        _http.Timeout = TimeSpan.FromSeconds(30);
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(settings.ApiKey + ":X")));
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    private async Task<T?> Send<T>(HttpMethod method, string path, object? body, bool allowNotFound, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, _baseUrl + "/" + path);
        if (body != null) request.Content = JsonContent.Create(body, options: Json);
        try
        {
            using var response = await _http.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.NotFound && allowNotFound) return default;
            if (!response.IsSuccessStatusCode) throw new MaxioException(response.StatusCode);
            return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw new MaxioException();
        }
        catch (HttpRequestException) { throw new MaxioException(); }
        catch (JsonException) { throw new MaxioException(); }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested) { throw new MaxioException(); }
    }

    public async Task<List<Product>> Products(CancellationToken ct)
    {
        var result = new List<Product>();
        for (var page = 1; ; page++)
        {
            var items = await Send<List<ProductEnvelope>>(HttpMethod.Get, $"product_families/handle:{Uri.EscapeDataString(Family)}/products.json?page={page}&per_page=200", null, false, ct) ?? throw new MaxioException();
            foreach (var item in items) if (item.Product != null && item.Product.ArchivedAt == null && !item.Product.RequireCreditCard && !string.IsNullOrEmpty(item.Product.Handle)) result.Add(item.Product);
            if (items.Count < 200) return result;
        }
    }

    public async Task<Site> ReadSite(CancellationToken ct) => (await Send<SiteEnvelope>(HttpMethod.Get, "site.json", null, false, ct))?.Site ?? throw new MaxioException();
    public async Task<Customer?> FindCustomer(string reference, CancellationToken ct) => (await Send<CustomerEnvelope>(HttpMethod.Get, "customers/lookup.json?reference=" + Uri.EscapeDataString(reference), null, true, ct))?.Customer;
    public async Task<Customer> CreateCustomer(string reference, string email, CancellationToken ct) =>
        (await Send<CustomerEnvelope>(HttpMethod.Post, "customers.json", new { customer = new { first_name = email, last_name = "Customer", email, reference } }, false, ct))?.Customer ?? throw new MaxioException();
    public async Task<Subscription?> FindSubscription(string reference, CancellationToken ct) => (await Send<SubscriptionEnvelope>(HttpMethod.Get, "subscriptions/lookup.json?reference=" + Uri.EscapeDataString(reference), null, true, ct))?.Subscription;
    public async Task<Subscription> CreateSubscription(long customerId, string handle, string reference, bool relationshipInvoicing, CancellationToken ct) =>
        (await Send<SubscriptionEnvelope>(HttpMethod.Post, "subscriptions.json", new { subscription = new { customer_id = customerId, product_handle = handle, reference, payment_collection_method = relationshipInvoicing ? "remittance" : "invoice" }, uniqueness_token = reference }, false, ct))?.Subscription ?? throw new MaxioException();
    public async Task<List<Subscription>> CustomerSubscriptions(long customerId, CancellationToken ct)
    {
        var result = new List<Subscription>();
        for (var page = 1; ; page++)
        {
            var items = await Send<List<SubscriptionEnvelope>>(HttpMethod.Get, $"customers/{customerId}/subscriptions.json?page={page}&per_page=200", null, false, ct) ?? throw new MaxioException();
            foreach (var item in items) if (item.Subscription != null) result.Add(item.Subscription);
            if (items.Count < 200) return result;
        }
    }
}

public sealed class ProductEnvelope { public Product? Product { get; set; } }
public sealed class Product { public string? Handle { get; set; } public string? Name { get; set; } public string? Description { get; set; } public long PriceInCents { get; set; } public int Interval { get; set; } public string? IntervalUnit { get; set; } public bool RequireCreditCard { get; set; } public DateTimeOffset? ArchivedAt { get; set; } public Family? ProductFamily { get; set; } }
public sealed class Family { public string? Handle { get; set; } }
public sealed class SiteEnvelope { public Site? Site { get; set; } }
public sealed class Site { public string? Currency { get; set; } public bool Test { get; set; } public bool RelationshipInvoicingEnabled { get; set; } }
public sealed class CustomerEnvelope { public Customer? Customer { get; set; } }
public sealed class Customer { public long Id { get; set; } public string? Reference { get; set; } }
public sealed class SubscriptionEnvelope { public Subscription? Subscription { get; set; } }
public sealed class Subscription { public long Id { get; set; } public string? State { get; set; } public string? Reference { get; set; } public long ProductPriceInCents { get; set; } public string? Currency { get; set; } public DateTimeOffset? CurrentPeriodEndsAt { get; set; } public string? PaymentCollectionMethod { get; set; } public Product? Product { get; set; } public Customer? Customer { get; set; } }

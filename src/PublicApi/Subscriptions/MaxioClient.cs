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
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioOptions
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }
}

// Shapes and routes in this client come from maxio-spec/maxio/openapi.yaml.
public sealed class MaxioClient
{
    private readonly HttpClient _http;
    private readonly MaxioOptions _options;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options, IConfiguration configuration)
    {
        _http = http;
        _options = options.Value;
        if (string.IsNullOrWhiteSpace(_options.ApiKey) || string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
            throw new InvalidOperationException("Maxio configuration is incomplete.");
        var address = _options.BaseUrl;
        if (string.IsNullOrWhiteSpace(address))
        {
            if (string.IsNullOrWhiteSpace(_options.Subdomain) || !System.Text.RegularExpressions.Regex.IsMatch(_options.Subdomain, "^[a-zA-Z0-9-]+$"))
                throw new InvalidOperationException("Maxio subdomain is invalid.");
            var environment = configuration["MAXIO_ENVIRONMENT"] ?? "US";
            var domain = environment.ToUpperInvariant() switch { "US" => "chargify.com", "EU" => "ebilling.maxio.com", _ => throw new InvalidOperationException("Maxio environment must be US or EU.") };
            address = $"https://{_options.Subdomain}.{domain}";
        }
        var baseUri = new Uri(address.TrimEnd('/') + "/", UriKind.Absolute);
        if (baseUri.Scheme != Uri.UriSchemeHttps && !baseUri.IsLoopback)
            throw new InvalidOperationException("Maxio requires HTTPS.");
        _http.BaseAddress = baseUri;
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(_options.ApiKey + ":x")));
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _http.Timeout = TimeSpan.FromSeconds(30);
    }

    private async Task<T?> Get<T>(string path, bool allowNotFound, CancellationToken ct)
    {
        using var response = await _http.GetAsync(path, ct);
        if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound) return default;
        if (!response.IsSuccessStatusCode) throw new MaxioException(response.StatusCode);
        return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw new MaxioException(response.StatusCode);
    }

    public async Task<(List<Product> Products, Site Site)> Plans(CancellationToken ct)
    {
        var products = new List<Product>();
        for (var page = 1; ; page++)
        {
            var family = Uri.EscapeDataString("handle:" + _options.ProductFamilyHandle);
            var batch = await Get<List<ProductEnvelope>>($"product_families/{family}/products.json?page={page}&per_page=200", false, ct) ?? throw new MaxioException(HttpStatusCode.BadGateway);
            foreach (var item in batch) if (item.Product.ArchivedAt == null && !string.IsNullOrEmpty(item.Product.Handle)) products.Add(item.Product);
            if (batch.Count < 200) break;
        }
        var site = await Get<SiteEnvelope>("site.json", false, ct) ?? throw new MaxioException(HttpStatusCode.BadGateway);
        if (site.Site == null || site.Site.Id <= 0 || string.IsNullOrWhiteSpace(site.Site.Currency)) throw new MaxioException(HttpStatusCode.BadGateway);
        return (products, site.Site);
    }

    public async Task<Customer?> FindCustomer(string reference, CancellationToken ct) =>
        (await Get<CustomerEnvelope>("customers/lookup.json?reference=" + Uri.EscapeDataString(reference), true, ct))?.Customer;

    public async Task<Customer> CreateCustomer(string reference, string email, CancellationToken ct)
    {
        // Identity's sample user has no personal-name fields; use the account name as the required name.
        var body = new { customer = new { first_name = email, last_name = email, email, reference } };
        using var response = await _http.PostAsJsonAsync("customers.json", body, Json, ct);
        if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            var existing = await FindCustomer(reference, ct);
            if (existing != null) return existing;
        }
        if (!response.IsSuccessStatusCode) throw new MaxioException(response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<CustomerEnvelope>(Json, ct))?.Customer ?? throw new MaxioException(response.StatusCode);
    }

    public async Task<List<Subscription>> CustomerSubscriptions(long customerId, CancellationToken ct)
    {
        var items = await Get<List<SubscriptionEnvelope>>($"customers/{customerId}/subscriptions.json", false, ct) ?? throw new MaxioException(HttpStatusCode.BadGateway);
        return items.ConvertAll(x => x.Subscription);
    }

    public async Task<Subscription> CreateSubscription(long customerId, string handle, string reference, string collectionMethod, CancellationToken ct)
    {
        using var response = await _http.PostAsJsonAsync("subscriptions.json", new { subscription = new { customer_id = customerId, product_handle = handle, reference, payment_collection_method = collectionMethod } }, Json, ct);
        if (!response.IsSuccessStatusCode) throw new MaxioException(response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<SubscriptionEnvelope>(Json, ct))?.Subscription ?? throw new MaxioException(response.StatusCode);
    }
}

public sealed class MaxioException : Exception
{
    public HttpStatusCode Status { get; }
    public MaxioException(HttpStatusCode status) : base("Maxio could not complete the request.") => Status = status;
}

public sealed class ProductEnvelope { public Product Product { get; set; } = null!; }
public sealed class CustomerEnvelope { public Customer Customer { get; set; } = null!; }
public sealed class SubscriptionEnvelope { public Subscription Subscription { get; set; } = null!; }
public sealed class SiteEnvelope { public Site Site { get; set; } = null!; }
public sealed class Site { public long Id { get; set; } public string Currency { get; set; } = ""; public bool RelationshipInvoicingEnabled { get; set; } }
public sealed class Customer { public long Id { get; set; } }
public sealed class Product
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public string Handle { get; set; } = "";
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public int Interval { get; set; }
    public string IntervalUnit { get; set; } = "";
    public DateTimeOffset? ArchivedAt { get; set; }
    public bool RequireCreditCard { get; set; }
}
public sealed class Subscription
{
    public long Id { get; set; }
    public string? Reference { get; set; }
    public string State { get; set; } = "";
    public long ProductPriceInCents { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? NextAssessmentAt { get; set; }
    public string? Currency { get; set; }
    public string? PaymentCollectionMethod { get; set; }
    public Product? Product { get; set; }
}

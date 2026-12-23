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
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public class MaxioOptions
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }
}

public record SubscriptionPlan(string Handle, string Name, long PriceInCents, int Interval, string IntervalUnit, bool RequiresPaymentMethod);
public record SubscriptionView(long Id, string? PlanHandle, string? PlanName, long PriceInCents, string? Currency, string? State, DateTimeOffset? NextBillingDate, int? Interval, string? IntervalUnit, string? PaymentCollectionMethod, long BalanceInCents);

public class MaxioException : Exception
{
    public HttpStatusCode? StatusCode { get; }
    public MaxioException(HttpStatusCode? statusCode = null) : base("The billing service could not complete the request.") => StatusCode = statusCode;
}

// Models and operations are restricted to maxio-spec/maxio/openapi.yaml and its schemas.
public class MaxioClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly HttpClient _http;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioClient> _logger;
    public string SiteKey => _http.BaseAddress!.AbsoluteUri.TrimEnd('/');
    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        _http = http;
        _logger = logger;
        _options = options.Value;
        if (string.IsNullOrWhiteSpace(_options.ApiKey) || string.IsNullOrWhiteSpace(_options.ProductFamilyHandle)) throw new MaxioException();
        var baseUrl = _options.BaseUrl;
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            if (string.IsNullOrWhiteSpace(_options.Subdomain) || !System.Text.RegularExpressions.Regex.IsMatch(_options.Subdomain, "^[A-Za-z0-9-]+$")) throw new MaxioException();
            baseUrl = $"https://{_options.Subdomain}.chargify.com";
        }
        if (!Uri.TryCreate(baseUrl.TrimEnd('/') + "/", UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && !uri.IsLoopback)) throw new MaxioException();
        _http.BaseAddress = uri;
        _http.Timeout = TimeSpan.FromSeconds(30);
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(_options.ApiKey + ":x")));
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    private async Task<T?> Send<T>(HttpMethod method, string path, object? body, bool allowNotFound, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body != null) request.Content = JsonContent.Create(body, options: JsonOptions);
        using var response = await _http.SendAsync(request, ct);
        if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound) return default;
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("Maxio {Method} {Path} returned {StatusCode}", method, path.Split('?')[0], (int)response.StatusCode);
            throw new MaxioException(response.StatusCode);
        }
        return await response.Content.ReadFromJsonAsync<T>(JsonOptions, ct) ?? throw new MaxioException();
    }

    public async Task<List<Product>> Products(CancellationToken ct)
    {
        var result = new List<Product>();
        for (var page = 1; ; page++)
        {
            var path = $"product_families/handle:{Uri.EscapeDataString(_options.ProductFamilyHandle!)}/products.json?per_page=200&page={page}";
            var items = await Send<List<ProductEnvelope>>(HttpMethod.Get, path, null, false, ct) ?? throw new MaxioException();
            foreach (var item in items) if (item.Product != null) result.Add(item.Product);
            if (items.Count < 200) return result;
        }
    }
    public async Task<Customer?> FindCustomer(string reference, CancellationToken ct) =>
        (await Send<CustomerEnvelope>(HttpMethod.Get, "customers/lookup.json?reference=" + Uri.EscapeDataString(reference), null, true, ct))?.Customer;

    public async Task<Customer> CreateCustomer(string reference, string email, CancellationToken ct) =>
        (await Send<CustomerEnvelope>(HttpMethod.Post, "customers.json", new { customer = new { first_name = email, last_name = "Customer", email, reference } }, false, ct))?.Customer ?? throw new MaxioException();

    public async Task<Subscription?> FindSubscription(string reference, CancellationToken ct) =>
        (await Send<SubscriptionEnvelope>(HttpMethod.Get, "subscriptions/lookup.json?reference=" + Uri.EscapeDataString(reference), null, true, ct))?.Subscription;

    public async Task<Subscription> CreateSubscription(long customerId, string handle, string reference, CancellationToken ct) =>
        (await Send<SubscriptionEnvelope>(HttpMethod.Post, "subscriptions.json", new { subscription = new { customer_id = customerId, product_handle = handle, reference, payment_collection_method = "remittance" } }, false, ct))?.Subscription ?? throw new MaxioException();

    public async Task<List<Subscription>> CustomerSubscriptions(long customerId, CancellationToken ct)
    {
        var items = await Send<List<SubscriptionEnvelope>>(HttpMethod.Get, $"customers/{customerId}/subscriptions.json", null, false, ct) ?? throw new MaxioException();
        var result = new List<Subscription>();
        foreach (var item in items) if (item.Subscription != null) result.Add(item.Subscription);
        return result;
    }

    public sealed class ProductEnvelope { public Product? Product { get; set; } }
    public sealed class CustomerEnvelope { public Customer? Customer { get; set; } }
    public sealed class SubscriptionEnvelope { public Subscription? Subscription { get; set; } }
    public sealed class Customer { public long Id { get; set; } public string? Reference { get; set; } }
    public sealed class Product
    {
        public string? Handle { get; set; }
        public string? Name { get; set; }
        public long PriceInCents { get; set; }
        public int Interval { get; set; }
        public string? IntervalUnit { get; set; }
        public bool RequireCreditCard { get; set; }
        public DateTimeOffset? ArchivedAt { get; set; }
        public Family? ProductFamily { get; set; }
    }
    public sealed class Family { public string? Handle { get; set; } }
    public sealed class Subscription
    {
        public long Id { get; set; }
        public string? Reference { get; set; }
        public string? State { get; set; }
        public long ProductPriceInCents { get; set; }
        public string? Currency { get; set; }
        public string? PaymentCollectionMethod { get; set; }
        public long BalanceInCents { get; set; }
        public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
        public Product? Product { get; set; }
        public Customer? Customer { get; set; }
        public SubscriptionView View() => new(Id, Product?.Handle, Product?.Name, ProductPriceInCents, Currency, State, CurrentPeriodEndsAt, Product?.Interval, Product?.IntervalUnit, PaymentCollectionMethod, BalanceInCents);
    }
}


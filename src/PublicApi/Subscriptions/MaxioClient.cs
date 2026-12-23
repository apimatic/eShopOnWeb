using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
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

public sealed record Plan(string Handle, string Name, string? Description, long PriceInCents, string Currency, int Interval, string IntervalUnit, string PaymentCollectionMethod, long? InitialChargeInCents, long? TrialPriceInCents, int? TrialInterval, string? TrialIntervalUnit, bool? InitialChargeAfterTrial);
public sealed record SubscriptionView(long Id, string? PlanHandle, string? PlanName, long PriceInCents, string? Currency, string? State, DateTimeOffset? NextBillingDate, string? PaymentCollectionMethod);

// The wire models and paths below follow maxio-spec/maxio/openapi.yaml.
public sealed class MaxioClient
{
    private readonly HttpClient _http;
    private readonly MaxioOptions _options;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { PropertyNameCaseInsensitive = true };

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options)
    {
        _http = http;
        _options = options.Value;
    }

    private void Configure()
    {
        if (string.IsNullOrWhiteSpace(_options.ApiKey) || string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
            throw new MaxioConfigurationException();
        var url = _options.BaseUrl;
        if (string.IsNullOrWhiteSpace(url))
        {
            var subdomain = _options.Subdomain;
            if (string.IsNullOrWhiteSpace(subdomain) || subdomain.Trim('-').Length == 0 || !System.Text.RegularExpressions.Regex.IsMatch(subdomain, "^[a-zA-Z0-9-]+$"))
                throw new MaxioConfigurationException();
            url = $"https://{subdomain}.chargify.com";
        }
        if (!Uri.TryCreate(url.TrimEnd('/') + "/", UriKind.Absolute, out var baseUri) ||
            (baseUri.Scheme != Uri.UriSchemeHttps && baseUri.Scheme != Uri.UriSchemeHttp))
            throw new MaxioConfigurationException();
        _http.BaseAddress = baseUri;
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(_options.ApiKey + ":x")));
    }

    private async Task<T?> Send<T>(HttpMethod method, string path, object? body = null, bool allowNotFound = false, CancellationToken ct = default)
    {
        if (_http.BaseAddress == null) Configure();
        using var request = new HttpRequestMessage(method, path);
        if (body != null) request.Content = JsonContent.Create(body);
        using var response = await _http.SendAsync(request, ct);
        if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound) return default;
        if (!response.IsSuccessStatusCode) throw new MaxioException(response.StatusCode);
        try
        {
            var result = await response.Content.ReadFromJsonAsync<T>(JsonOptions, ct);
            return result ?? throw new JsonException("Empty Maxio response");
        }
        catch (JsonException) { throw new MaxioException(HttpStatusCode.BadGateway); }
    }

    public async Task<IReadOnlyList<Plan>> Plans(CancellationToken ct)
    {
        var site = await Send<SiteEnvelope>(HttpMethod.Get, "site.json", ct: ct);
        if (string.IsNullOrWhiteSpace(site?.Site?.Currency)) throw new MaxioException(HttpStatusCode.BadGateway);
        var collectionMethod = site.Site.RelationshipInvoicingEnabled == true ? "remittance" : "invoice";
        var result = new List<Plan>();
        var family = Uri.EscapeDataString("handle:" + _options.ProductFamilyHandle);
        for (var page = 1; ; page++)
        {
            var products = await Send<ProductEnvelope[]>(HttpMethod.Get, $"product_families/{family}/products.json?page={page}&per_page=200", ct: ct) ?? throw new MaxioException(HttpStatusCode.BadGateway);
            foreach (var wrapper in products)
            {
                var p = wrapper.Product;
                if (p != null && !string.IsNullOrWhiteSpace(p.Handle) && p.ArchivedAt == null && !p.RequireCreditCard)
                    result.Add(new Plan(p.Handle, p.Name ?? p.Handle, p.Description, p.PriceInCents, site.Site.Currency, p.Interval, p.IntervalUnit ?? "", collectionMethod, p.InitialChargeInCents, p.TrialPriceInCents, p.TrialInterval, p.TrialIntervalUnit, p.InitialChargeAfterTrial));
            }
            if (products.Length < 200) break;
        }
        return result;
    }

    public async Task<Customer?> FindCustomer(string reference, CancellationToken ct) =>
        (await Send<CustomerEnvelope>(HttpMethod.Get, "customers/lookup.json?reference=" + Uri.EscapeDataString(reference), allowNotFound: true, ct: ct))?.Customer;

    public async Task<Customer> EnsureCustomer(string reference, string email, CancellationToken ct)
    {
        var customer = await FindCustomer(reference, ct);
        if (customer != null) return customer;
        try
        {
            var name = email.Split('@')[0];
            var result = await Send<CustomerEnvelope>(HttpMethod.Post, "customers.json", new { customer = new { first_name = name, last_name = "Customer", email, reference } }, ct: ct);
            return result?.Customer ?? throw new MaxioException(HttpStatusCode.BadGateway);
        }
        catch (MaxioException ex) when (ex.Status == HttpStatusCode.UnprocessableEntity)
        {
            // The unique customer reference resolves concurrent customer creates.
            var existing = await FindCustomer(reference, ct);
            if (existing == null) throw;
            return existing;
        }
    }

    public async Task<RemoteSubscription?> FindSubscription(string reference, CancellationToken ct) =>
        (await Send<SubscriptionEnvelope>(HttpMethod.Get, "subscriptions/lookup.json?reference=" + Uri.EscapeDataString(reference), allowNotFound: true, ct: ct))?.Subscription;

    public async Task<RemoteSubscription> CreateSubscription(long customerId, string handle, string reference, string collectionMethod, CancellationToken ct)
    {
        var result = await Send<SubscriptionEnvelope>(HttpMethod.Post, "subscriptions.json", new { subscription = new { customer_id = customerId, product_handle = handle, reference, payment_collection_method = collectionMethod } }, ct: ct);
        return result?.Subscription ?? throw new MaxioException(HttpStatusCode.BadGateway);
    }

    public async Task<IReadOnlyList<SubscriptionView>> CustomerSubscriptions(long customerId, CancellationToken ct)
    {
        var subscriptions = await Send<SubscriptionEnvelope[]>(HttpMethod.Get, $"customers/{customerId}/subscriptions.json", ct: ct) ?? throw new MaxioException(HttpStatusCode.BadGateway);
        var result = new List<SubscriptionView>();
        foreach (var item in subscriptions)
            if (item.Subscription != null) result.Add(item.Subscription.View());
        return result;
    }

    public sealed class SiteEnvelope { public Site? Site { get; set; } }
    public sealed class Site { public string? Currency { get; set; } [JsonPropertyName("relationship_invoicing_enabled")] public bool? RelationshipInvoicingEnabled { get; set; } }
    public sealed class ProductEnvelope { public Product? Product { get; set; } }
    public sealed class Product
    {
        public string? Handle { get; set; }
        public string? Name { get; set; }
        public string? Description { get; set; }
        [JsonPropertyName("price_in_cents")] public long PriceInCents { get; set; }
        public int Interval { get; set; }
        [JsonPropertyName("interval_unit")] public string? IntervalUnit { get; set; }
        [JsonPropertyName("archived_at")] public DateTimeOffset? ArchivedAt { get; set; }
        [JsonPropertyName("require_credit_card")] public bool RequireCreditCard { get; set; }
        [JsonPropertyName("initial_charge_in_cents")] public long? InitialChargeInCents { get; set; }
        [JsonPropertyName("trial_price_in_cents")] public long? TrialPriceInCents { get; set; }
        [JsonPropertyName("trial_interval")] public int? TrialInterval { get; set; }
        [JsonPropertyName("trial_interval_unit")] public string? TrialIntervalUnit { get; set; }
        [JsonPropertyName("initial_charge_after_trial")] public bool? InitialChargeAfterTrial { get; set; }
    }
    public sealed class CustomerEnvelope { public Customer? Customer { get; set; } }
    public sealed class Customer { public long Id { get; set; } public string? Reference { get; set; } }
    public sealed class SubscriptionEnvelope { public RemoteSubscription? Subscription { get; set; } }
    public sealed class RemoteSubscription
    {
        public long Id { get; set; }
        public string? Reference { get; set; }
        public string? State { get; set; }
        public string? Currency { get; set; }
        [JsonPropertyName("payment_collection_method")] public string? PaymentCollectionMethod { get; set; }
        public Customer? Customer { get; set; }
        public Product? Product { get; set; }
        [JsonPropertyName("product_price_in_cents")] public long ProductPriceInCents { get; set; }
        [JsonPropertyName("current_period_ends_at")] public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
        public SubscriptionView View() => new(Id, Product?.Handle, Product?.Name, ProductPriceInCents, Currency, State, CurrentPeriodEndsAt, PaymentCollectionMethod);
    }
}

public sealed class MaxioException : Exception
{
    public HttpStatusCode Status { get; }
    public MaxioException(HttpStatusCode status) : base("Maxio request failed") => Status = status;
}
public sealed class MaxioConfigurationException : Exception { }

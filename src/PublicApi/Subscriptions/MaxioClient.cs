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

public class MaxioOptions
{
    public string ApiKey { get; set; } = "";
    public string Subdomain { get; set; } = "";
    public string ProductFamilyHandle { get; set; } = "";
    public string? BaseUrl { get; set; }
}

public sealed class MaxioException : Exception
{
    public HttpStatusCode? StatusCode { get; }
    public MaxioException(HttpStatusCode? statusCode) : base("Maxio request failed.") => StatusCode = statusCode;
}

public record PlanDto(string Handle, string Name, long PriceInCents, string Currency, int Interval, string IntervalUnit, bool RequiresPaymentMethod, string PaymentCollectionMethod,
    long? InitialChargeInCents, bool? InitialChargeAfterTrial, long? TrialPriceInCents, int? TrialInterval, string? TrialIntervalUnit,
    int? ExpirationInterval, string? ExpirationIntervalUnit, bool? Taxable);
public record SubscriptionDto(long Id, string? ProductHandle, string? ProductName, long ProductPriceInCents, string? Currency, string? State, DateTimeOffset? NextBillingDate, int? Interval, string? IntervalUnit, string? PaymentCollectionMethod);
public sealed record SubscribeRequest(string ProductHandle, string FirstName, string LastName);

public class MaxioClient
{
    private readonly HttpClient _http;
    private readonly MaxioOptions _options;
    public string SiteKey { get; }
    public string Family => _options.ProductFamilyHandle;

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options)
    {
        _options = options.Value;
        if (string.IsNullOrWhiteSpace(_options.ApiKey) || (string.IsNullOrWhiteSpace(_options.Subdomain) && string.IsNullOrWhiteSpace(_options.BaseUrl)) ||
            string.IsNullOrWhiteSpace(_options.ProductFamilyHandle) || _options.ProductFamilyHandle.Length > 100)
            throw new InvalidOperationException("Maxio configuration is incomplete or invalid.");
        var baseUrl = string.IsNullOrWhiteSpace(_options.BaseUrl) ? $"https://{_options.Subdomain}.chargify.com/" : _options.BaseUrl;
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && !(uri.IsLoopback && uri.Scheme == Uri.UriSchemeHttp)) || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            throw new InvalidOperationException("Maxio BaseUrl must be an HTTPS API base URL (HTTP is allowed only on loopback).");
        _http = http;
        _http.BaseAddress = uri;
        _http.Timeout = TimeSpan.FromSeconds(30);
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(_options.ApiKey + ":X")));
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        SiteKey = uri.GetLeftPart(UriPartial.Path).TrimEnd('/').ToLowerInvariant();
        if (SiteKey.Length > 100) throw new InvalidOperationException("Maxio BaseUrl is too long.");
    }

    // Preserve a configured base path even if the override has no trailing slash.
    private Uri Url(string path) => new(_http.BaseAddress!.AbsoluteUri.TrimEnd('/') + "/" + path);
    private static string Escape(string value) => Uri.EscapeDataString(value);

    private async Task<T?> Get<T>(string path, bool allowNotFound, CancellationToken ct)
    {
        using var response = await _http.GetAsync(Url(path), ct);
        if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound) return default;
        if (!response.IsSuccessStatusCode) throw new MaxioException(response.StatusCode);
        try { return await response.Content.ReadFromJsonAsync<T>(cancellationToken: ct) ?? throw new MaxioException(response.StatusCode); }
        catch (JsonException) { throw new MaxioException(response.StatusCode); }
    }

    private async Task<T> Post<T>(string path, object body, CancellationToken ct)
    {
        using var response = await _http.PostAsJsonAsync(Url(path), body, ct);
        if (!response.IsSuccessStatusCode) throw new MaxioException(response.StatusCode);
        try { return await response.Content.ReadFromJsonAsync<T>(cancellationToken: ct) ?? throw new MaxioException(response.StatusCode); }
        catch (JsonException) { throw new MaxioException(response.StatusCode); }
    }

    public async Task<Site> ReadSite(CancellationToken ct) =>
        (await Get<SiteEnvelope>("site.json", false, ct))?.Site ?? throw new MaxioException(null);

    public async Task<string> Currency(CancellationToken ct) =>
        (await ReadSite(ct)).Currency ?? throw new MaxioException(null);

    public async Task<List<PlanDto>> Plans(CancellationToken ct)
    {
        var site = await ReadSite(ct);
        var currency = site.Currency ?? throw new MaxioException(null);
        var collectionMethod = site.RelationshipInvoicingEnabled switch { true => "remittance", false => "invoice", _ => throw new MaxioException(null) };
        var result = new List<PlanDto>();
        for (var page = 1; ; page++)
        {
            var products = await Get<List<ProductEnvelope>>($"product_families/handle:{Escape(Family)}/products.json?page={page}&per_page=200", false, ct) ?? throw new MaxioException(null);
            foreach (var item in products)
            {
                var p = item.Product;
                if (p?.Handle != null && p.Name != null && p.ArchivedAt == null && p.IntervalUnit != null &&
                    p.PriceInCents is long price && p.Interval > 0 && p.RequireCreditCard is bool requiresPayment)
                    result.Add(new PlanDto(p.Handle, p.Name, price, currency, p.Interval, p.IntervalUnit, requiresPayment, collectionMethod,
                        p.InitialChargeInCents, p.InitialChargeAfterTrial, p.TrialPriceInCents, p.TrialInterval, p.TrialIntervalUnit,
                        p.ExpirationInterval, p.ExpirationIntervalUnit, p.Taxable));
            }
            if (products.Count < 200) return result;
        }
    }

    public async Task<Customer?> FindCustomer(string reference, CancellationToken ct) =>
        (await Get<CustomerEnvelope>($"customers/lookup.json?reference={Escape(reference)}", true, ct))?.Customer;

    public async Task<Customer> CreateCustomer(string reference, string email, string firstName, string lastName, CancellationToken ct)
    {
        try
        {
            return (await Post<CustomerEnvelope>("customers.json", new { customer = new { first_name = firstName, last_name = lastName, email, reference }, uniqueness_token = Guid.NewGuid().ToString() }, ct)).Customer ?? throw new MaxioException(null);
        }
        catch (MaxioException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity || ex.StatusCode == HttpStatusCode.Conflict)
        {
            return await FindCustomer(reference, ct) ?? throw new MaxioException(ex.StatusCode);
        }
    }

    public async Task<Subscription?> FindSubscription(string reference, CancellationToken ct) =>
        (await Get<SubscriptionEnvelope>($"subscriptions/lookup.json?reference={Escape(reference)}", true, ct))?.Subscription;

    public async Task<Subscription> CreateSubscription(long customerId, string productHandle, string reference, string collectionMethod, CancellationToken ct) =>
        (await Post<SubscriptionEnvelope>("subscriptions.json", new { subscription = new { customer_id = customerId, product_handle = productHandle, reference, payment_collection_method = collectionMethod }, uniqueness_token = reference }, ct)).Subscription ?? throw new MaxioException(null);

    public async Task<List<Subscription>> CustomerSubscriptions(long customerId, CancellationToken ct)
    {
        var result = new List<Subscription>();
        // The site-wide listing explicitly documents customer filtering and pagination.
        for (var page = 1; ; page++)
        {
            var items = await Get<List<SubscriptionEnvelope>>($"subscriptions.json?customer_id={customerId}&page={page}&per_page=200", false, ct) ?? throw new MaxioException(null);
            foreach (var item in items) if (item.Subscription != null) result.Add(item.Subscription);
            if (items.Count < 200) return result;
        }
    }

    public static SubscriptionDto ToDto(Subscription s, string currency) => new(s.Id, s.Product?.Handle, s.Product?.Name,
        s.ProductPriceInCents ?? throw new MaxioException(null), s.Currency ?? currency, s.State, s.CurrentPeriodEndsAt, s.Product?.Interval, s.Product?.IntervalUnit, s.PaymentCollectionMethod);
}

public class SiteEnvelope { public Site? Site { get; set; } }
public class Site { public string? Currency { get; set; } [JsonPropertyName("relationship_invoicing_enabled")] public bool? RelationshipInvoicingEnabled { get; set; } }
public class ProductEnvelope { public Product? Product { get; set; } }
public class Product
{
    public string? Handle { get; set; }
    public string? Name { get; set; }
    [JsonPropertyName("price_in_cents")] public long? PriceInCents { get; set; }
    public int Interval { get; set; }
    [JsonPropertyName("interval_unit")] public string? IntervalUnit { get; set; }
    [JsonPropertyName("initial_charge_in_cents")] public long? InitialChargeInCents { get; set; }
    [JsonPropertyName("initial_charge_after_trial")] public bool? InitialChargeAfterTrial { get; set; }
    [JsonPropertyName("trial_price_in_cents")] public long? TrialPriceInCents { get; set; }
    [JsonPropertyName("trial_interval")] public int? TrialInterval { get; set; }
    [JsonPropertyName("trial_interval_unit")] public string? TrialIntervalUnit { get; set; }
    [JsonPropertyName("expiration_interval")] public int? ExpirationInterval { get; set; }
    [JsonPropertyName("expiration_interval_unit")] public string? ExpirationIntervalUnit { get; set; }
    public bool? Taxable { get; set; }
    [JsonPropertyName("require_credit_card")] public bool? RequireCreditCard { get; set; }
    [JsonPropertyName("archived_at")] public DateTimeOffset? ArchivedAt { get; set; }
    [JsonPropertyName("product_family")] public ProductFamily? ProductFamily { get; set; }
}
public class ProductFamily { public string? Handle { get; set; } }
public class CustomerEnvelope { public Customer? Customer { get; set; } }
public class Customer { public long Id { get; set; } public string? Reference { get; set; } }
public class SubscriptionEnvelope { public Subscription? Subscription { get; set; } }
public class Subscription
{
    public long Id { get; set; }
    public string? Reference { get; set; }
    public string? State { get; set; }
    public string? Currency { get; set; }
    public Customer? Customer { get; set; }
    public Product? Product { get; set; }
    [JsonPropertyName("payment_collection_method")] public string? PaymentCollectionMethod { get; set; }
    [JsonPropertyName("product_price_in_cents")] public long? ProductPriceInCents { get; set; }
    [JsonPropertyName("current_period_ends_at")] public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class MaxioOptions
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }
}

public sealed record Plan(string Handle, string Name, long PriceInCents, int Interval, string IntervalUnit, string Currency);
public sealed record Subscription(long Id, string? PlanHandle, string? PlanName, long PriceInCents, string Currency, string State, DateTimeOffset? NextBillingDate, string? PaymentCollectionMethod);

public sealed class MaxioException : Exception
{
    public HttpStatusCode? Status { get; }
    public MaxioException(HttpStatusCode? status = null) : base("The billing service could not complete the request.") => Status = status;
}

// This client deliberately does not log billing payloads, credentials, or customer references.
public sealed class MaxioClient : IDisposable
{
    private readonly MaxioOptions _options;
    private readonly HttpClient _http;

    public MaxioClient(IOptions<MaxioOptions> options) : this(options, new HttpClientHandler { AllowAutoRedirect = false }) { }
    public MaxioClient(IOptions<MaxioOptions> options, HttpMessageHandler handler)
    {
        _options = options.Value;
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
    }

    private HttpRequestMessage Request(HttpMethod method, string path)
    {
        if (string.IsNullOrWhiteSpace(_options.ApiKey) || string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
            throw new MaxioException();
        string? root = _options.BaseUrl;
        if (string.IsNullOrWhiteSpace(root))
        {
            if (string.IsNullOrWhiteSpace(_options.Subdomain) || _options.Subdomain.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))
                throw new MaxioException();
            root = $"https://{_options.Subdomain}.chargify.com";
        }
        if (!Uri.TryCreate(root.TrimEnd('/') + "/", UriKind.Absolute, out var baseUri) ||
            (baseUri.Scheme != Uri.UriSchemeHttps && baseUri.Scheme != Uri.UriSchemeHttp))
            throw new MaxioException();
        var request = new HttpRequestMessage(method, new Uri(baseUri, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(_options.ApiKey + ":X")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return request;
    }

    private async Task<T?> Send<T>(HttpMethod method, string path, object? body, bool allowNotFound, CancellationToken ct)
    {
        using var request = Request(method, path);
        if (body != null) request.Content = JsonContent.Create(body);
        try
        {
            using var response = await _http.SendAsync(request, ct);
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound) return default;
            if (!response.IsSuccessStatusCode) throw new MaxioException(response.StatusCode);
            var result = await response.Content.ReadFromJsonAsync<T>(cancellationToken: ct);
            return result is null ? throw new MaxioException() : result;
        }
        catch (HttpRequestException) { throw new MaxioException(); }
        catch (System.Text.Json.JsonException) { throw new MaxioException(); }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested) { throw new MaxioException(); }
    }

    private static string Escape(string value) => Uri.EscapeDataString(value);
    public async Task<SiteData> Site(CancellationToken ct) =>
        (await Send<SiteEnvelope>(HttpMethod.Get, "site.json", null, false, ct))?.Site ?? throw new MaxioException();

    public async Task<IReadOnlyList<Plan>> Plans(CancellationToken ct)
    {
        var currency = (await Site(ct)).Currency ?? throw new MaxioException();
        var plans = new List<Plan>();
        for (var page = 1; ; page++)
        {
            var products = await Send<ProductEnvelope[]>(HttpMethod.Get, $"product_families/handle:{Escape(_options.ProductFamilyHandle!)}/products.json?per_page=200&page={page}", null, false, ct) ?? throw new MaxioException();
            plans.AddRange(products.Select(x => x.Product).Where(x => x?.Handle != null && x.ArchivedAt == null).Select(x => new Plan(x!.Handle!, x.Name ?? "", x.PriceInCents, x.Interval, x.IntervalUnit ?? "", currency)));
            if (products.Length < 200) break;
        }
        return plans;
    }

    public async Task<CustomerData?> FindCustomer(string reference, CancellationToken ct) =>
        (await Send<CustomerEnvelope>(HttpMethod.Get, $"customers/lookup.json?reference={Escape(reference)}", null, true, ct))?.Customer;

    public async Task<CustomerData> EnsureCustomer(string reference, string email, CancellationToken ct)
    {
        var existing = await FindCustomer(reference, ct);
        if (existing != null) return existing;
        try
        {
            var result = await Send<CustomerEnvelope>(HttpMethod.Post, "customers.json", new { customer = new { first_name = email.Split('@')[0], last_name = "Customer", email, reference } }, false, ct);
            return result?.Customer ?? throw new MaxioException();
        }
        catch (MaxioException e) when (e.Status == HttpStatusCode.UnprocessableEntity || e.Status == HttpStatusCode.Conflict)
        {
            var customer = await FindCustomer(reference, ct);
            if (customer == null) throw;
            return customer;
        }
    }

    public async Task<SubscriptionData?> FindSubscription(string reference, CancellationToken ct) =>
        (await Send<SubscriptionEnvelope>(HttpMethod.Get, $"subscriptions/lookup.json?reference={Escape(reference)}", null, true, ct))?.Subscription;

    public async Task<SubscriptionData> CreateSubscription(string handle, long customerId, string reference, string collectionMethod, CancellationToken ct) =>
        (await Send<SubscriptionEnvelope>(HttpMethod.Post, "subscriptions.json", new { subscription = new { product_handle = handle, customer_id = customerId, reference, payment_collection_method = collectionMethod }, uniqueness_token = reference }, false, ct))?.Subscription ?? throw new MaxioException();

    public async Task<IReadOnlyList<SubscriptionData>> CustomerSubscriptions(long customerId, CancellationToken ct) =>
        (await Send<SubscriptionEnvelope[]>(HttpMethod.Get, $"customers/{customerId}/subscriptions.json", null, false, ct) ?? throw new MaxioException()).Select(x => x.Subscription ?? throw new MaxioException()).ToArray();

    public void Dispose() => _http.Dispose();
}

public sealed class SiteEnvelope { public SiteData? Site { get; set; } }
public sealed class SiteData { public string? Currency { get; set; } [JsonPropertyName("relationship_invoicing_enabled")] public bool RelationshipInvoicingEnabled { get; set; } }
public sealed class CustomerEnvelope { public CustomerData? Customer { get; set; } }
public sealed class CustomerData { public long Id { get; set; } public string? Reference { get; set; } }
public sealed class ProductEnvelope { public ProductData? Product { get; set; } }
public sealed class ProductData
{
    public string? Name { get; set; }
    public string? Handle { get; set; }
    [JsonPropertyName("price_in_cents")] public long PriceInCents { get; set; }
    public int Interval { get; set; }
    [JsonPropertyName("interval_unit")] public string? IntervalUnit { get; set; }
    [JsonPropertyName("archived_at")] public DateTimeOffset? ArchivedAt { get; set; }
}
public sealed class SubscriptionEnvelope { public SubscriptionData? Subscription { get; set; } }
public sealed class SubscriptionData
{
    public long Id { get; set; }
    public string? State { get; set; }
    public CustomerData? Customer { get; set; }
    public ProductData? Product { get; set; }
    [JsonPropertyName("product_price_in_cents")] public long ProductPriceInCents { get; set; }
    [JsonPropertyName("current_period_ends_at")] public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    [JsonPropertyName("payment_collection_method")] public string? PaymentCollectionMethod { get; set; }
}

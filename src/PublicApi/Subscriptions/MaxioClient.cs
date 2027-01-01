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

public sealed class MaxioUnavailableException : Exception
{
    public MaxioUnavailableException() : base("Billing is temporarily unavailable. Please try again later.") { }
}

public sealed class MaxioClient
{
    private static readonly SemaphoreSlim RequestSlots = new(4, 4);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly HttpClient _http;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioClient> _logger;

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        _http = http;
        _options = options.Value;
        _logger = logger;
    }

    private async Task<T?> Send<T>(HttpMethod method, string path, object? body, bool allowNotFound, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_options.ApiKey) || string.IsNullOrWhiteSpace(_options.ProductFamilyHandle)) throw new MaxioUnavailableException();
        var baseUrl = _options.BaseUrl;
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            if (string.IsNullOrWhiteSpace(_options.Subdomain) || _options.Subdomain.IndexOfAny(new[] { '/', ':', '?', '#', '@', '\\' }) >= 0) throw new MaxioUnavailableException();
            baseUrl = $"https://{_options.Subdomain}.chargify.com";
        }
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri) ||
            (baseUri.Scheme != Uri.UriSchemeHttps && !(baseUri.IsLoopback && baseUri.Scheme == Uri.UriSchemeHttp)) ||
            !string.IsNullOrEmpty(baseUri.UserInfo) || !string.IsNullOrEmpty(baseUri.Query) || !string.IsNullOrEmpty(baseUri.Fragment)) throw new MaxioUnavailableException();

        using var request = new HttpRequestMessage(method, $"{baseUrl.TrimEnd('/')}/{path}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(_options.ApiKey + ":X")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body != null) request.Content = JsonContent.Create(body, options: Json);
        await RequestSlots.WaitAsync(ct);
        try
        {
            using var response = await _http.SendAsync(request, ct);
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound) return default;
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Maxio returned HTTP {StatusCode} for a {Method} request.", (int)response.StatusCode, method.Method);
                throw new MaxioUnavailableException();
            }
            return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw new MaxioUnavailableException();
        }
        catch (HttpRequestException) { throw new MaxioUnavailableException(); }
        catch (JsonException) { throw new MaxioUnavailableException(); }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested) { throw new MaxioUnavailableException(); }
        finally { RequestSlots.Release(); }
    }

    public async Task<string> Currency(CancellationToken ct) => (await Send<SiteEnvelope>(HttpMethod.Get, "site.json", null, false, ct))!.Site.Currency;

    public async Task<List<MaxioProduct>> Products(CancellationToken ct)
    {
        var products = new List<MaxioProduct>();
        for (var page = 1; ; page++)
        {
            var path = $"product_families/handle:{Uri.EscapeDataString(_options.ProductFamilyHandle ?? "")}/products.json?per_page=200&page={page}";
            var batch = await Send<List<ProductEnvelope>>(HttpMethod.Get, path, null, false, ct) ?? throw new MaxioUnavailableException();
            foreach (var item in batch) if (item.Product.ArchivedAt == null && !string.IsNullOrWhiteSpace(item.Product.Handle)) products.Add(item.Product);
            if (batch.Count < 200) return products;
        }
    }

    public async Task<MaxioCustomer?> Customer(string reference, CancellationToken ct) =>
        (await Send<CustomerEnvelope>(HttpMethod.Get, $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", null, true, ct))?.Customer;

    public async Task<MaxioCustomer> CreateCustomer(string reference, string email, CancellationToken ct) =>
        (await Send<CustomerEnvelope>(HttpMethod.Post, "customers.json", new { customer = new { reference, first_name = "eShop", last_name = "Shopper", email }, uniqueness_token = Guid.NewGuid().ToString() }, false, ct))!.Customer;

    public async Task<MaxioSubscription?> SubscriptionByReference(string reference, CancellationToken ct) =>
        (await Send<SubscriptionEnvelope>(HttpMethod.Get, $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", null, true, ct))?.Subscription;

    public async Task<MaxioSubscription> Subscription(long id, CancellationToken ct) =>
        (await Send<SubscriptionEnvelope>(HttpMethod.Get, $"subscriptions/{id}.json", null, false, ct))!.Subscription;

    public async Task<MaxioSubscription> CreateSubscription(long customerId, string handle, string reference, string token, CancellationToken ct) =>
        (await Send<SubscriptionEnvelope>(HttpMethod.Post, "subscriptions.json", new { subscription = new { customer_id = customerId, product_handle = handle, reference, payment_collection_method = "remittance" }, uniqueness_token = token }, false, ct))!.Subscription;

    public async Task<List<MaxioSubscription>> CustomerSubscriptions(long id, CancellationToken ct)
    {
        var data = await Send<List<SubscriptionEnvelope>>(HttpMethod.Get, $"customers/{id}/subscriptions.json", null, false, ct) ?? throw new MaxioUnavailableException();
        return data.ConvertAll(x => x.Subscription);
    }
}

public sealed class SiteEnvelope { public MaxioSite Site { get; set; } = null!; }
public sealed class MaxioSite { public string Currency { get; set; } = null!; }
public sealed class ProductEnvelope { public MaxioProduct Product { get; set; } = null!; }
public sealed class MaxioProduct
{
    public string Name { get; set; } = null!;
    public string Handle { get; set; } = null!;
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public int Interval { get; set; }
    public string IntervalUnit { get; set; } = null!;
    public DateTimeOffset? ArchivedAt { get; set; }
    public bool RequireCreditCard { get; set; }
}
public sealed class CustomerEnvelope { public MaxioCustomer Customer { get; set; } = null!; }
public sealed class MaxioCustomer { public long Id { get; set; } public string? Reference { get; set; } }
public sealed class SubscriptionEnvelope { public MaxioSubscription Subscription { get; set; } = null!; }
public sealed class MaxioSubscription
{
    public long Id { get; set; }
    public string State { get; set; } = null!;
    public string? PaymentCollectionMethod { get; set; }
    public long ProductPriceInCents { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public MaxioProduct? Product { get; set; }
    public MaxioCustomer Customer { get; set; } = null!;
}

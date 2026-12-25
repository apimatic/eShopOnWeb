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

// Wire shapes and routes are defined in maxio-spec/maxio/openapi.yaml.
internal sealed class MaxioClient
{
    private readonly HttpClient _http;
    private readonly MaxioOptions _options;
    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options)
    {
        _http = http;
        _options = options.Value;
        if (string.IsNullOrWhiteSpace(_options.ApiKey) || string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
            throw new InvalidOperationException("Maxio configuration is incomplete.");
        var url = _options.BaseUrl;
        if (string.IsNullOrWhiteSpace(url))
        {
            if (string.IsNullOrWhiteSpace(_options.Subdomain) || Uri.CheckHostName(_options.Subdomain + ".chargify.com") != UriHostNameType.Dns || _options.Subdomain.Contains('.'))
                throw new InvalidOperationException("Maxio subdomain is invalid.");
            url = $"https://{_options.Subdomain}.chargify.com";
        }
        if (!Uri.TryCreate(url, UriKind.Absolute, out var address) || (address.Scheme != Uri.UriSchemeHttps && !address.IsLoopback) || !string.IsNullOrEmpty(address.UserInfo) || !string.IsNullOrEmpty(address.Query) || !string.IsNullOrEmpty(address.Fragment))
            throw new InvalidOperationException("Maxio base URL is invalid.");
        _http.BaseAddress = new Uri(address.AbsoluteUri.TrimEnd('/') + "/");
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(_options.ApiKey + ":x")));
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _http.Timeout = TimeSpan.FromSeconds(30);
    }
    public string SiteKey => _http.BaseAddress!.AbsoluteUri;
    public string Family => _options.ProductFamilyHandle;

    private async Task<T?> Send<T>(HttpMethod method, string path, object? body, bool allowNotFound, CancellationToken ct) where T : class
    {
        using var request = new HttpRequestMessage(method, path);
        if (body != null) request.Content = JsonContent.Create(body);
        using var response = await _http.SendAsync(request, ct);
        if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode) throw new MaxioException((int)response.StatusCode);
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(cancellationToken: ct) ?? throw new MaxioException(502);
        }
        catch (JsonException) { throw new MaxioException(502); }
    }
    public async Task<MaxioSite> Site(CancellationToken ct) =>
        (await Send<MaxioSiteEnvelope>(HttpMethod.Get, "site.json", null, false, ct))!.Site;
    public async Task<List<MaxioProduct>> Products(CancellationToken ct)
    {
        var products = new List<MaxioProduct>();
        for (var page = 1; ; page++)
        {
            var result = await Send<List<MaxioProductEnvelope>>(HttpMethod.Get, $"product_families/handle:{Uri.EscapeDataString(Family)}/products.json?per_page=200&page={page}", null, false, ct);
            foreach (var item in result!) if (item.Product is { ArchivedAt: null, Handle: not null }) products.Add(item.Product);
            if (result!.Count < 200) return products;
        }
    }
    public async Task<MaxioCustomer?> Customer(string reference, CancellationToken ct) =>
        (await Send<MaxioCustomerEnvelope>(HttpMethod.Get, "customers/lookup.json?reference=" + Uri.EscapeDataString(reference), null, true, ct))?.Customer;
    public async Task<MaxioCustomer> CreateCustomer(string reference, string email, CancellationToken ct) =>
        (await Send<MaxioCustomerEnvelope>(HttpMethod.Post, "customers.json", new { customer = new { first_name = "Shopper", last_name = "Account", email, reference } }, false, ct))!.Customer;
    public async Task<MaxioSubscription?> FindSubscription(string reference, CancellationToken ct) =>
        (await Send<MaxioSubscriptionEnvelope>(HttpMethod.Get, "subscriptions/lookup.json?reference=" + Uri.EscapeDataString(reference), null, true, ct))?.Subscription;
    public async Task<MaxioSubscription> CreateSubscription(long customerId, string productHandle, string reference, string collectionMethod, CancellationToken ct) =>
        (await Send<MaxioSubscriptionEnvelope>(HttpMethod.Post, "subscriptions.json", new { subscription = new { customer_id = customerId, product_handle = productHandle, payment_collection_method = collectionMethod, reference } }, false, ct))!.Subscription;
    public async Task<List<MaxioSubscriptionEnvelope>> Subscriptions(long customerId, CancellationToken ct) =>
        (await Send<List<MaxioSubscriptionEnvelope>>(HttpMethod.Get, $"customers/{customerId}/subscriptions.json", null, false, ct))!;
}
internal sealed class MaxioException : Exception
{
    public int Status { get; }
    public MaxioException(int status) : base("Maxio request failed.") => Status = status;
}



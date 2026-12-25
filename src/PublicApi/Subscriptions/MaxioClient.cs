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

// Contract: maxio-spec/maxio/openapi.yaml and its referenced schemas.
public sealed class MaxioClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly HttpClient _http;
    private readonly MaxioOptions _options;
    private readonly Uri _baseUri;

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options)
    {
        _http = http;
        _options = options.Value;
        if (string.IsNullOrWhiteSpace(_options.ApiKey) || string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
            throw new MaxioException("Maxio is not configured.");
        var address = _options.BaseUrl;
        if (string.IsNullOrWhiteSpace(address))
        {
            if (string.IsNullOrWhiteSpace(_options.Subdomain) || !System.Text.RegularExpressions.Regex.IsMatch(_options.Subdomain, "^[A-Za-z0-9-]+$"))
                throw new MaxioException("Maxio is not configured.");
            address = $"https://{_options.Subdomain}.chargify.com";
        }
        if (!Uri.TryCreate(address.TrimEnd('/') + "/", UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) ||
            !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            throw new MaxioException("Maxio base URL is invalid.");
        _baseUri = uri;
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(_options.ApiKey + ":x")));
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public string Scope => _baseUri.AbsoluteUri;
    public string Family => _options.ProductFamilyHandle!;

    private async Task<T?> Send<T>(HttpMethod method, string path, object? body, bool allowNotFound, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, new Uri(_baseUri, path));
        if (body != null) request.Content = JsonContent.Create(body, options: Json);
        using var response = await _http.SendAsync(request, ct);
        if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound) return default;
        if (!response.IsSuccessStatusCode) throw new MaxioException("Maxio could not complete the request.", (int)response.StatusCode);
        try { return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw new MaxioException("Maxio returned an empty response."); }
        catch (JsonException) { throw new MaxioException("Maxio returned an invalid response."); }
    }

    public async Task<List<MaxioProduct>> Products(CancellationToken ct)
    {
        var result = new List<MaxioProduct>();
        for (var page = 1; ; page++)
        {
            var rows = await Send<List<MaxioProductEnvelope>>(HttpMethod.Get, $"product_families/handle:{Uri.EscapeDataString(Family)}/products.json?per_page=200&page={page}", null, false, ct) ?? throw new MaxioException("Maxio returned an empty response.");
            foreach (var row in rows) if (row.Product != null) result.Add(row.Product);
            if (rows.Count < 200) return result;
        }
    }
    public async Task<MaxioSite> Site(CancellationToken ct) => (await Send<MaxioSiteEnvelope>(HttpMethod.Get, "site.json", null, false, ct))?.Site ?? throw new MaxioException("Maxio returned an invalid site.");
    public async Task<MaxioCustomer?> Customer(string reference, CancellationToken ct) => (await Send<MaxioCustomerEnvelope>(HttpMethod.Get, "customers/lookup.json?reference=" + Uri.EscapeDataString(reference), null, true, ct))?.Customer;
    public async Task<MaxioCustomer> CreateCustomer(string reference, string email, CancellationToken ct)
    {
        try
        {
            var result = await Send<MaxioCustomerEnvelope>(HttpMethod.Post, "customers.json", new { customer = new { first_name = email, last_name = "Customer", email, reference } }, false, ct);
            return result?.Customer ?? throw new MaxioException("Maxio returned an invalid customer.");
        }
        catch (MaxioException ex) when (ex.StatusCode == 422)
        {
            // A concurrent request may have created the same unique customer reference.
            var customer = await Customer(reference, ct);
            if (customer != null) return customer;
            throw;
        }
    }
    public async Task<MaxioSubscription?> Subscription(string reference, CancellationToken ct) => (await Send<MaxioSubscriptionEnvelope>(HttpMethod.Get, "subscriptions/lookup.json?reference=" + Uri.EscapeDataString(reference), null, true, ct))?.Subscription;
    public async Task<MaxioSubscription> CreateSubscription(long customerId, string productHandle, string reference, string collectionMethod, CancellationToken ct)
    {
        var result = await Send<MaxioSubscriptionEnvelope>(HttpMethod.Post, "subscriptions.json", new { subscription = new { customer_id = customerId, product_handle = productHandle, reference, payment_collection_method = collectionMethod } }, false, ct);
        return result?.Subscription ?? throw new MaxioException("Maxio returned an invalid subscription.");
    }
    public async Task<List<MaxioSubscriptionEnvelope>> CustomerSubscriptions(long customerId, CancellationToken ct) =>
        await Send<List<MaxioSubscriptionEnvelope>>(HttpMethod.Get, $"customers/{customerId}/subscriptions.json", null, false, ct) ?? throw new MaxioException("Maxio returned an empty response.");
}

public sealed class MaxioException : Exception
{
    public int? StatusCode { get; }
    public MaxioException(string message, int? statusCode = null) : base(message) => StatusCode = statusCode;
}

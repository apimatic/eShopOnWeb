using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

// Paths, wrappers and fields used here are defined in maxio-spec/maxio/openapi.yaml.
public sealed class MaxioClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly HttpClient _http;
    private readonly MaxioOptions _options;

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options)
    {
        _http = http;
        _options = options.Value;
    }

    private void Configure()
    {
        if (string.IsNullOrWhiteSpace(_options.ApiKey) || string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
            throw new MaxioException("Maxio is not configured.", 503);
        string address;
        if (!string.IsNullOrWhiteSpace(_options.BaseUrl)) address = _options.BaseUrl;
        else
        {
            if (string.IsNullOrWhiteSpace(_options.Subdomain) || !Regex.IsMatch(_options.Subdomain, @"\A[a-zA-Z0-9](?:[a-zA-Z0-9-]*[a-zA-Z0-9])?\z"))
                throw new MaxioException("Maxio is not configured.", 503);
            address = $"https://{_options.Subdomain}.chargify.com";
        }
        if (!Uri.TryCreate(address.TrimEnd('/') + "/", UriKind.Absolute, out var baseUri) ||
            (baseUri.Scheme != Uri.UriSchemeHttps && baseUri.Scheme != Uri.UriSchemeHttp) ||
            !string.IsNullOrEmpty(baseUri.UserInfo) || !string.IsNullOrEmpty(baseUri.Query) || !string.IsNullOrEmpty(baseUri.Fragment))
            throw new MaxioException("Maxio base URL is invalid.", 503);
        _http.BaseAddress = baseUri;
        _http.Timeout = TimeSpan.FromSeconds(30);
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(_options.ApiKey + ":x")));
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    private bool _configured;
    private async Task<T?> Send<T>(HttpMethod method, string path, object? body, bool allowNotFound, CancellationToken cancellationToken)
    {
        if (!_configured) { Configure(); _configured = true; }
        try
        {
            using var request = new HttpRequestMessage(method, path);
            if (body != null) request.Content = JsonContent.Create(body, options: Json);
            using var response = await _http.SendAsync(request, cancellationToken);
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound) return default;
            if (!response.IsSuccessStatusCode)
                throw new MaxioException(response.StatusCode == HttpStatusCode.UnprocessableEntity ? "Maxio rejected the request." : "Maxio is unavailable or rejected the request.", response.StatusCode == HttpStatusCode.UnprocessableEntity ? 422 : 502);
            var value = await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken);
            return value ?? throw new MaxioException("Maxio returned an invalid response.", 502);
        }
        catch (MaxioException) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or NotSupportedException)
        {
            throw new MaxioException("Maxio is unavailable or returned an invalid response.", 502);
        }
    }

    internal async Task<List<Product>> GetProducts(CancellationToken ct)
    {
        var families = await Send<List<FamilyEnvelope>>(HttpMethod.Get, "product_families.json", null, false, ct);
        var family = families!.Find(f => f.ProductFamily.Handle == _options.ProductFamilyHandle && f.ProductFamily.ArchivedAt == null)?.ProductFamily
            ?? throw new MaxioException("The configured Maxio product family was not found.", 503);
        var products = new List<Product>();
        for (var page = 1; ; page++)
        {
            var result = await Send<List<ProductEnvelope>>(HttpMethod.Get, $"product_families/{family.Id}/products.json?per_page=200&page={page}", null, false, ct);
            foreach (var item in result!) if (item.Product.ArchivedAt == null && !string.IsNullOrWhiteSpace(item.Product.Handle)) products.Add(item.Product);
            if (result.Count < 200) break;
        }
        return products;
    }

    internal async Task<Site> GetSite(CancellationToken ct) => (await Send<SiteEnvelope>(HttpMethod.Get, "site.json", null, false, ct))!.Site;
    internal async Task<Customer?> FindCustomer(string reference, CancellationToken ct) => (await Send<CustomerEnvelope>(HttpMethod.Get, $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", null, true, ct))?.Customer;
    internal async Task<Customer> CreateCustomer(string reference, string email, string firstName, string lastName, CancellationToken ct) =>
        (await Send<CustomerEnvelope>(HttpMethod.Post, "customers.json", new { customer = new { reference, email, first_name = firstName, last_name = lastName } }, false, ct))!.Customer;
    internal async Task<MaxioSubscription?> FindSubscription(string reference, CancellationToken ct) => (await Send<SubscriptionEnvelope>(HttpMethod.Get, $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", null, true, ct))?.Subscription;
    internal async Task<MaxioSubscription> CreateSubscription(long customerId, string handle, string reference, string collectionMethod, CancellationToken ct) =>
        (await Send<SubscriptionEnvelope>(HttpMethod.Post, "subscriptions.json", new { subscription = new { customer_id = customerId, product_handle = handle, reference, payment_collection_method = collectionMethod } }, false, ct))!.Subscription;
    internal async Task<List<SubscriptionEnvelope>> GetCustomerSubscriptions(long customerId, CancellationToken ct) =>
        (await Send<List<SubscriptionEnvelope>>(HttpMethod.Get, $"customers/{customerId}/subscriptions.json", null, false, ct))!;
}

public sealed class MaxioException : Exception
{
    public int StatusCode { get; }
    public MaxioException(string message, int statusCode) : base(message) => StatusCode = statusCode;
}

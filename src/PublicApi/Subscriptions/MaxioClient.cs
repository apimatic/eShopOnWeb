using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioOptions
{
    public string ApiKey { get; set; } = "";
    public string Subdomain { get; set; } = "";
    public string ProductFamilyHandle { get; set; } = "";
    public string BaseUrl { get; set; } = "";
}

public sealed class MaxioException : Exception
{
    public HttpStatusCode? Status { get; }
    public MaxioException(string message, HttpStatusCode? status = null) : base(message) => Status = status;
}

public sealed class MaxioClient
{
    private readonly HttpClient _http;
    public MaxioOptions Options { get; }

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options)
    {
        _http = http;
        Options = options.Value;
        if (string.IsNullOrWhiteSpace(Options.ApiKey) || string.IsNullOrWhiteSpace(Options.ProductFamilyHandle) ||
            (string.IsNullOrWhiteSpace(Options.BaseUrl) && string.IsNullOrWhiteSpace(Options.Subdomain)))
            throw new MaxioException("Maxio configuration is incomplete.");
        var address = string.IsNullOrWhiteSpace(Options.BaseUrl) ? $"https://{Options.Subdomain}.chargify.com/" : Options.BaseUrl;
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)) ||
            !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            throw new MaxioException("Invalid Maxio base URL.");
        _http.BaseAddress = new Uri(uri.AbsoluteUri.TrimEnd('/') + "/");
        _http.Timeout = TimeSpan.FromSeconds(30);
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(Options.ApiKey + ":x")));
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    private async Task<JsonNode?> SendAsync(HttpMethod method, string path, object? body = null, bool allowNotFound = false, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body != null) request.Content = JsonContent.Create(body);
        using var response = await _http.SendAsync(request, ct);
        if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode) throw new MaxioException("Maxio rejected or could not complete the request.", response.StatusCode);
        try { return JsonNode.Parse(await response.Content.ReadAsStringAsync(ct)) ?? throw new MaxioException("Maxio returned an empty response."); }
        catch (System.Text.Json.JsonException) { throw new MaxioException("Maxio returned an invalid response."); }
    }

    public Task<JsonNode?> Site(CancellationToken ct) => SendAsync(HttpMethod.Get, "site.json", ct: ct);
    public Task<JsonNode?> Customer(string reference, CancellationToken ct) => SendAsync(HttpMethod.Get, "customers/lookup.json?reference=" + Uri.EscapeDataString(reference), allowNotFound: true, ct: ct);
    public Task<JsonNode?> Subscription(string reference, CancellationToken ct) => SendAsync(HttpMethod.Get, "subscriptions/lookup.json?reference=" + Uri.EscapeDataString(reference), allowNotFound: true, ct: ct);
    public Task<JsonNode?> CustomerSubscriptions(long id, CancellationToken ct) => SendAsync(HttpMethod.Get, $"customers/{id}/subscriptions.json", ct: ct);
    public Task<JsonNode?> CreateCustomer(string reference, string email, CancellationToken ct) => SendAsync(HttpMethod.Post, "customers.json", new { customer = new { first_name = email, last_name = "Customer", email, reference } }, ct: ct);
    public Task<JsonNode?> CreateSubscription(long customerId, string handle, string reference, string collectionMethod, CancellationToken ct) => SendAsync(HttpMethod.Post, "subscriptions.json", new { subscription = new { customer_id = customerId, product_handle = handle, reference, payment_collection_method = collectionMethod } }, ct: ct);

    public async Task<List<JsonNode>> Products(CancellationToken ct)
    {
        var products = new List<JsonNode>();
        var family = Uri.EscapeDataString("handle:" + Options.ProductFamilyHandle);
        for (var page = 1; ; page++)
        {
            var result = await SendAsync(HttpMethod.Get, $"product_families/{family}/products.json?per_page=200&page={page}", ct: ct);
            if (result is not JsonArray array) throw new MaxioException("Maxio returned an invalid product list.");
            foreach (var item in array) if (item?["product"] is JsonNode product) products.Add(product);
            if (array.Count < 200) return products;
        }
    }
}

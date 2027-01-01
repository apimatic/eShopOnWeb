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

public class MaxioOptions
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }
}

public sealed class MaxioException : Exception
{
    public HttpStatusCode Status { get; }
    public MaxioException(HttpStatusCode status) : base($"Billing service returned HTTP {(int)status}.") => Status = status;
}

public class MaxioClient
{
    private static readonly SemaphoreSlim Slots = new(4, 4);
    private static long _blockedUntilUtcTicks;
    private readonly HttpClient _http;
    private readonly MaxioOptions _options;
    public string SiteKey { get; }

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options)
    {
        _http = http;
        _options = options.Value;
        if (string.IsNullOrWhiteSpace(_options.ApiKey) || string.IsNullOrWhiteSpace(_options.ProductFamilyHandle) ||
            (string.IsNullOrWhiteSpace(_options.BaseUrl) && string.IsNullOrWhiteSpace(_options.Subdomain)))
            throw new InvalidOperationException("Maxio configuration is incomplete.");
        var baseUrl = string.IsNullOrWhiteSpace(_options.BaseUrl) ? $"https://{_options.Subdomain}.chargify.com" : _options.BaseUrl;
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && !(uri.IsLoopback && uri.Scheme == Uri.UriSchemeHttp)) ||
            !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment) || !string.IsNullOrEmpty(uri.UserInfo))
            throw new InvalidOperationException("Maxio:BaseUrl must be an HTTPS API base URL.");
        SiteKey = uri.AbsoluteUri.TrimEnd('/');
        _http.BaseAddress = new Uri(SiteKey + "/");
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(_options.ApiKey + ":X")));
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    private async Task<JsonNode?> Send(HttpMethod method, string path, object? payload = null, bool allowNotFound = false)
    {
        await Slots.WaitAsync();
        try
        {
            if (DateTime.UtcNow.Ticks < Interlocked.Read(ref _blockedUntilUtcTicks))
                throw new MaxioException(HttpStatusCode.TooManyRequests);
            using var request = new HttpRequestMessage(method, path);
            if (payload != null) request.Content = JsonContent.Create(payload);
            using var response = await _http.SendAsync(request);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                Interlocked.Exchange(ref _blockedUntilUtcTicks, DateTime.UtcNow.AddMinutes(2).Ticks);
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode) throw new MaxioException(response.StatusCode);
            return JsonNode.Parse(await response.Content.ReadAsStringAsync()) ?? throw new InvalidOperationException("Empty billing response.");
        }
        finally { Slots.Release(); }
    }

    private static string Escape(string value) => Uri.EscapeDataString(value);
    private async Task<List<JsonNode>> List(string path)
    {
        var results = new List<JsonNode>();
        for (var page = 1; ; page++)
        {
            var array = (await Send(HttpMethod.Get, $"{path}{(path.Contains('?') ? '&' : '?')}per_page=200&page={page}"))!.AsArray();
            foreach (var item in array) if (item != null) results.Add(item);
            if (array.Count == 0) return results;
        }
    }

    public async Task<(List<JsonNode> Products, string Currency, string CollectionMethod)> Plans()
    {
        var site = await Send(HttpMethod.Get, "site.json");
        var currency = site!["site"]!["currency"]!.GetValue<string>();
        var family = Escape(_options.ProductFamilyHandle!);
        var collectionMethod = site["site"]!["relationship_invoicing_enabled"]?.GetValue<bool>() == true ? "remittance" : "invoice";
        return (await List($"product_families/handle:{family}/products.json"), currency, collectionMethod);
    }

    public async Task<JsonNode?> Customer(string reference) =>
        (await Send(HttpMethod.Get, $"customers/lookup.json?reference={Escape(reference)}", allowNotFound: true))?["customer"];

    public async Task CreateCustomer(string reference, string email, string firstName, string lastName) =>
        _ = await Send(HttpMethod.Post, "customers.json", new { customer = new { reference, email, first_name = firstName, last_name = lastName }, uniqueness_token = Guid.NewGuid().ToString() });

    public async Task<JsonNode?> FindSubscription(string reference) =>
        (await Send(HttpMethod.Get, $"subscriptions/lookup.json?reference={Escape(reference)}", allowNotFound: true))?["subscription"];

    public async Task<JsonNode> ReadSubscription(long id) =>
        (await Send(HttpMethod.Get, $"subscriptions/{id}.json"))!["subscription"]!;

    public async Task<List<JsonNode>> CustomerSubscriptions(long customerId) =>
        await List($"customers/{customerId}/subscriptions.json");

    public async Task<JsonNode> CreateSubscription(string customerReference, string productHandle, string reference, string collectionMethod) =>
        (await Send(HttpMethod.Post, "subscriptions.json", new
        {
            subscription = new { customer_reference = customerReference, product_handle = productHandle, reference, payment_collection_method = collectionMethod },
            uniqueness_token = reference
        }))!["subscription"]!;
}

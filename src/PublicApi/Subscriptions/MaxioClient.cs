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

public sealed class MaxioOptions
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }
}

public sealed class MaxioException : Exception
{
    public HttpStatusCode Status { get; }
    public MaxioException(HttpStatusCode status) : base("Maxio could not complete the request.") => Status = status;
}

public sealed class MaxioClient
{
    private static readonly SemaphoreSlim Gate = new(4, 4);
    private readonly HttpClient _http;
    private readonly MaxioOptions _options;

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options)
    {
        _http = http;
        _options = options.Value;
    }

    public string Family => !string.IsNullOrWhiteSpace(_options.ProductFamilyHandle)
        ? _options.ProductFamilyHandle : throw new InvalidOperationException("Maxio product family is not configured.");

    private async Task<JsonElement?> Send(HttpMethod method, string path, object? body, bool allowNotFound, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_options.ApiKey) ||
            (string.IsNullOrWhiteSpace(_options.BaseUrl) && string.IsNullOrWhiteSpace(_options.Subdomain)))
            throw new InvalidOperationException("Maxio is not configured.");

        var baseUrl = string.IsNullOrWhiteSpace(_options.BaseUrl) ? $"https://{_options.Subdomain}.chargify.com" : _options.BaseUrl;
        var baseUri = new Uri(baseUrl.TrimEnd('/') + "/", UriKind.Absolute);
        if (baseUri.Scheme != Uri.UriSchemeHttps && baseUri.Host != "localhost" && baseUri.Host != "127.0.0.1")
            throw new InvalidOperationException("Maxio requires HTTPS.");
        using var request = new HttpRequestMessage(method, new Uri(baseUri, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(_options.ApiKey + ":X")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body != null) request.Content = JsonContent.Create(body);
        await Gate.WaitAsync(ct);
        try
        {
            using var response = await _http.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.NotFound && allowNotFound) return null;
            if (!response.IsSuccessStatusCode) throw new MaxioException(response.StatusCode);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            return json.RootElement.Clone();
        }
        finally { Gate.Release(); }
    }

    private static string Escape(string value) => Uri.EscapeDataString(value);
    public Task<JsonElement?> Site(CancellationToken ct) => Send(HttpMethod.Get, "site.json", null, false, ct);
    public Task<JsonElement?> Customer(string reference, CancellationToken ct) => Send(HttpMethod.Get, $"customers/lookup.json?reference={Escape(reference)}", null, true, ct);
    public Task<JsonElement?> CreateCustomer(object body, CancellationToken ct) => Send(HttpMethod.Post, "customers.json", body, false, ct);
    public Task<JsonElement?> CustomerSubscriptions(long id, CancellationToken ct) => Send(HttpMethod.Get, $"customers/{id}/subscriptions.json", null, false, ct);
    public Task<JsonElement?> FindSubscription(string reference, CancellationToken ct) => Send(HttpMethod.Get, $"subscriptions/lookup.json?reference={Escape(reference)}", null, true, ct);
    public Task<JsonElement?> ReadSubscription(long id, CancellationToken ct) => Send(HttpMethod.Get, $"subscriptions/{id}.json", null, false, ct);
    public Task<JsonElement?> CreateSubscription(object body, CancellationToken ct) => Send(HttpMethod.Post, "subscriptions.json", body, false, ct);

    public async Task<List<JsonElement>> Products(CancellationToken ct)
    {
        var items = new List<JsonElement>();
        for (var page = 1; ; page++)
        {
            var result = await Send(HttpMethod.Get, $"product_families/handle:{Escape(Family)}/products.json?page={page}&per_page=200", null, false, ct);
            var entries = result!.Value;
            if (entries.ValueKind != JsonValueKind.Array) throw new JsonException("Invalid Maxio product response.");
            foreach (var item in entries.EnumerateArray()) items.Add(item.GetProperty("product"));
            if (entries.GetArrayLength() == 0) return items;
        }
    }
}

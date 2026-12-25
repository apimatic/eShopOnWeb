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

public sealed class MaxioException : Exception
{
    public HttpStatusCode? Status { get; }
    public MaxioException(HttpStatusCode? status = null) : base("The billing service could not complete the request.") => Status = status;
}

public sealed class MaxioClient
{
    private readonly HttpClient _http;
    private readonly MaxioSettings _settings;
    public MaxioClient(HttpClient http, IOptions<MaxioSettings> settings)
    {
        _http = http;
        _settings = settings.Value;
        if (string.IsNullOrWhiteSpace(_settings.ApiKey) || string.IsNullOrWhiteSpace(_settings.ProductFamilyHandle))
            throw new InvalidOperationException("Maxio API key and product family handle must be configured.");
        var url = _settings.BaseUrl;
        if (string.IsNullOrWhiteSpace(url))
        {
            if (string.IsNullOrWhiteSpace(_settings.Subdomain) || !System.Text.RegularExpressions.Regex.IsMatch(_settings.Subdomain, "^[a-zA-Z0-9-]+$"))
                throw new InvalidOperationException("Maxio subdomain must be configured.");
            url = $"https://{_settings.Subdomain}.chargify.com";
        }
        if (!Uri.TryCreate(url.TrimEnd('/') + "/", UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)))
            throw new InvalidOperationException("Maxio base URL must use HTTPS (HTTP is allowed only on loopback).");
        _http.BaseAddress = uri;
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(_settings.ApiKey + ":x")));
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _http.Timeout = TimeSpan.FromSeconds(30);
    }

    private async Task<T?> Send<T>(HttpMethod method, string path, object? body, bool allowNotFound, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(method, path);
            if (body != null) request.Content = JsonContent.Create(body);
            using var response = await _http.SendAsync(request, ct);
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound) return default;
            if (!response.IsSuccessStatusCode) throw new MaxioException(response.StatusCode);
            return await response.Content.ReadFromJsonAsync<T>(cancellationToken: ct) ?? throw new MaxioException();
        }
        catch (HttpRequestException) { throw new MaxioException(); }
        catch (JsonException) { throw new MaxioException(); }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested) { throw new MaxioException(); }
    }

    public async Task<MaxioSite> GetSite(CancellationToken ct) =>
        (await Send<MaxioEnvelope<MaxioSite>>(HttpMethod.Get, "site.json", null, false, ct))?.Site ?? throw new MaxioException();

    public async Task<List<MaxioProduct>> GetProducts(CancellationToken ct)
    {
        var products = new List<MaxioProduct>();
        for (var page = 1; ; page++)
        {
            var path = $"product_families/handle:{Uri.EscapeDataString(_settings.ProductFamilyHandle)}/products.json?per_page=200&page={page}";
            var result = await Send<List<MaxioEnvelope<MaxioProduct>>>(HttpMethod.Get, path, null, false, ct) ?? throw new MaxioException();
            foreach (var item in result) products.Add(item.Product ?? throw new MaxioException());
            if (result.Count < 200) return products;
        }
    }

    public async Task<MaxioCustomer?> FindCustomer(string reference, CancellationToken ct)
    {
        var result = await Send<MaxioEnvelope<MaxioCustomer>>(HttpMethod.Get, "customers/lookup.json?reference=" + Uri.EscapeDataString(reference), null, true, ct);
        return result == null ? null : result.Customer ?? throw new MaxioException();
    }
    public async Task<MaxioCustomer> CreateCustomer(string reference, string email, CancellationToken ct) =>
        (await Send<MaxioEnvelope<MaxioCustomer>>(HttpMethod.Post, "customers.json", new { customer = new { first_name = email.Split('@')[0], last_name = "Customer", email, reference } }, false, ct))?.Customer ?? throw new MaxioException();
    public async Task<MaxioSubscription?> FindSubscription(string reference, CancellationToken ct)
    {
        var result = await Send<MaxioEnvelope<MaxioSubscription>>(HttpMethod.Get, "subscriptions/lookup.json?reference=" + Uri.EscapeDataString(reference), null, true, ct);
        return result == null ? null : result.Subscription ?? throw new MaxioException();
    }
    public async Task<MaxioSubscription> CreateSubscription(string handle, long customerId, string reference, string collectionMethod, CancellationToken ct) =>
        (await Send<MaxioEnvelope<MaxioSubscription>>(HttpMethod.Post, "subscriptions.json", new { subscription = new { product_handle = handle, customer_id = customerId, reference, payment_collection_method = collectionMethod } }, false, ct))?.Subscription ?? throw new MaxioException();
    public async Task<List<MaxioSubscription>> ListSubscriptions(long customerId, CancellationToken ct)
    {
        var result = await Send<List<MaxioEnvelope<MaxioSubscription>>>(HttpMethod.Get, $"customers/{customerId}/subscriptions.json", null, false, ct) ?? throw new MaxioException();
        var subscriptions = new List<MaxioSubscription>();
        foreach (var item in result) subscriptions.Add(item.Subscription ?? throw new MaxioException());
        return subscriptions;
    }
}

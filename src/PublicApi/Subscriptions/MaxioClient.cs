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
    public HttpStatusCode? StatusCode { get; }
    public MaxioException(HttpStatusCode? statusCode = null) : base("The billing service could not complete the request.") => StatusCode = statusCode;
}

public sealed class MaxioClient
{
    private readonly HttpClient _http;
    private readonly MaxioSettings _settings;
    public string Scope { get; }
    public string Family => _settings.ProductFamilyHandle;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public MaxioClient(HttpClient http, IOptions<MaxioSettings> options)
    {
        _settings = options.Value;
        if (string.IsNullOrWhiteSpace(_settings.ApiKey) || string.IsNullOrWhiteSpace(_settings.ProductFamilyHandle))
            throw new InvalidOperationException("Maxio:ApiKey and Maxio:ProductFamilyHandle must be configured.");
        if (string.IsNullOrWhiteSpace(_settings.BaseUrl) && string.IsNullOrWhiteSpace(_settings.Subdomain))
            throw new InvalidOperationException("Configure Maxio:Subdomain or Maxio:BaseUrl.");
        var baseUrl = string.IsNullOrWhiteSpace(_settings.BaseUrl)
            ? $"https://{_settings.Subdomain}.chargify.com/" : _settings.BaseUrl;
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && !(uri.IsLoopback && uri.Scheme == Uri.UriSchemeHttp)) ||
            !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            throw new InvalidOperationException("Maxio:BaseUrl must be an HTTPS base URL (HTTP is permitted only on loopback).");
        Scope = baseUrl.TrimEnd('/');
        _http = http;
        _http.Timeout = TimeSpan.FromSeconds(30);
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes(_settings.ApiKey + ":X")));
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    private static string Escape(string value) => Uri.EscapeDataString(value);
    private string Url(string relative) => Scope + "/" + relative;

    private async Task<T?> Send<T>(HttpMethod method, string path, object? body, bool allowNotFound, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(method, Url(path));
            if (body != null) request.Content = JsonContent.Create(body, options: Json);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound) return default;
            if (!response.IsSuccessStatusCode) throw new MaxioException(response.StatusCode);
            return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw new MaxioException();
        }
        catch (HttpRequestException) { throw new MaxioException(); }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested) { throw new MaxioException(); }
        catch (JsonException) { throw new MaxioException(); }
    }

    internal async Task<MaxioSite> Site(CancellationToken ct)
    {
        var result = await Send<Envelope<MaxioSite>>(HttpMethod.Get, "site.json", null, false, ct);
        return !string.IsNullOrWhiteSpace(result?.Site?.Currency) ? result.Site : throw new MaxioException();
    }

    internal async Task<List<MaxioProduct>> Products(CancellationToken ct)
    {
        var result = new List<MaxioProduct>();
        for (var page = 1; ; page++)
        {
            var items = await Send<List<Envelope<MaxioProduct>>>(HttpMethod.Get,
                $"product_families/handle:{Escape(Family)}/products.json?per_page=200&page={page}", null, false, ct)
                ?? throw new MaxioException();
            foreach (var item in items)
                if (item.Product != null && item.Product.ArchivedAt == null && !string.IsNullOrWhiteSpace(item.Product.Handle))
                    result.Add(item.Product);
            if (items.Count < 200) return result;
        }
    }

    internal async Task<MaxioCustomer?> FindCustomer(string reference, CancellationToken ct) =>
        (await Send<Envelope<MaxioCustomer>>(HttpMethod.Get, $"customers/lookup.json?reference={Escape(reference)}", null, true, ct))?.Customer;

    internal async Task<MaxioCustomer> EnsureCustomer(string reference, string email, string firstName, string lastName, CancellationToken ct)
    {
        var customer = await FindCustomer(reference, ct);
        if (customer != null) return customer;
        try
        {
            var result = await Send<Envelope<MaxioCustomer>>(HttpMethod.Post, "customers.json", new
            {
                customer = new { reference, email, first_name = firstName, last_name = lastName },
                uniqueness_token = Guid.NewGuid().ToString()
            }, false, ct);
            return result?.Customer ?? throw new MaxioException();
        }
        catch (MaxioException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity || ex.StatusCode == HttpStatusCode.Conflict)
        {
            // The reference is unique, including when another request created the customer concurrently.
            var existing = await FindCustomer(reference, ct);
            if (existing == null) throw;
            return existing;
        }
    }

    internal async Task<MaxioSubscription?> FindSubscription(string reference, CancellationToken ct) =>
        (await Send<Envelope<MaxioSubscription>>(HttpMethod.Get, $"subscriptions/lookup.json?reference={Escape(reference)}", null, true, ct))?.Subscription;

    internal async Task<MaxioSubscription> CreateSubscription(long customerId, string planHandle, string reference, string collectionMethod, CancellationToken ct)
    {
        var result = await Send<Envelope<MaxioSubscription>>(HttpMethod.Post, "subscriptions.json", new
        {
            subscription = new { customer_id = customerId, product_handle = planHandle, reference, payment_collection_method = collectionMethod },
            uniqueness_token = reference
        }, false, ct);
        return result?.Subscription ?? throw new MaxioException();
    }

    internal async Task<List<MaxioSubscription>> CustomerSubscriptions(long customerId, CancellationToken ct)
    {
        var items = await Send<List<Envelope<MaxioSubscription>>>(HttpMethod.Get,
            $"customers/{customerId}/subscriptions.json", null, false, ct) ?? throw new MaxioException();
        var result = new List<MaxioSubscription>();
        foreach (var item in items) if (item.Subscription != null) result.Add(item.Subscription);
        return result;
    }
}

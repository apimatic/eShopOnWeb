using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions.Maxio;

public sealed class MaxioClient : IMaxioClient
{
    private const int PageSize = 200;
    private readonly HttpClient _httpClient;
    private readonly string _baseUrl;
    private readonly string _familyHandle;
    private readonly AuthenticationHeaderValue _authorization;

    public MaxioClient(HttpClient httpClient, IOptions<MaxioOptions> options)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        var settings = (options ?? throw new ArgumentNullException(nameof(options))).Value;
        if (settings == null) throw new ArgumentException("Maxio settings are required.", nameof(options));
        if (string.IsNullOrWhiteSpace(settings.ApiKey) || settings.ApiKey.Contains(':') || ContainsControl(settings.ApiKey))
            throw new ArgumentException("A valid Maxio API key is required.", nameof(options));
        if (string.IsNullOrWhiteSpace(settings.ProductFamilyHandle))
            throw new ArgumentException("A Maxio product family handle is required.", nameof(options));

        var baseUrl = settings.BaseUrl;
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            var site = settings.Subdomain;
            if (string.IsNullOrWhiteSpace(site) || site.Length > 63 || site[0] == '-' || site[site.Length - 1] == '-')
                throw new ArgumentException("A valid Maxio subdomain is required.", nameof(options));
            foreach (var c in site)
                if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-'))
                    throw new ArgumentException("A valid Maxio subdomain is required.", nameof(options));
            baseUrl = $"https://{site}.chargify.com";
        }
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)) ||
            string.IsNullOrEmpty(uri.Host) || !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            throw new ArgumentException("Maxio BaseUrl must be an HTTPS URL, or an HTTP loopback URL for testing, without credentials, query or fragment.", nameof(options));

        // Preserve a configured path prefix instead of replacing it with an API-relative path.
        _baseUrl = baseUrl.EndsWith("/", StringComparison.Ordinal) ? baseUrl : baseUrl + "/";
        _familyHandle = settings.ProductFamilyHandle;
        _authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(settings.ApiKey + ":x")));
    }

    public async Task<IReadOnlyList<MaxioProduct>> GetProductsAsync(CancellationToken ct)
    {
        var site = await SendAsync<SiteEnvelope>(HttpMethod.Get, "site.json", "read site", null, false, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(site?.Site?.Currency)) throw new MaxioException("read site");
        var products = await GetPagesAsync<ProductEnvelope, MaxioProduct>(
            $"product_families/handle:{Uri.EscapeDataString(_familyHandle)}/products.json?",
            "list products", e => e?.Product, ValidateProduct, p => p.Id, null, ct).ConfigureAwait(false);
        return products.Select(p => p with { Currency = site.Site.Currency }).ToList();
    }

    public async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        RequireValue(reference, nameof(reference));
        // The lookup operation documents no not-found response. The list operation
        // supports reference search and empty pages; compare exact references locally.
        var customers = await GetPagesAsync<CustomerEnvelope, MaxioCustomer>(
            $"customers.json?q={Uri.EscapeDataString(reference)}&", "find customer", e => e?.Customer, ValidateCustomer, c => c.Id,
            c => string.Equals(c.Reference, reference, StringComparison.Ordinal), ct).ConfigureAwait(false);
        return customers.Count == 0 ? null : customers[customers.Count - 1];
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(string firstName, string lastName, string email, string reference, CancellationToken ct)
    {
        RequireValue(firstName, nameof(firstName));
        RequireValue(lastName, nameof(lastName));
        RequireValue(email, nameof(email));
        RequireValue(reference, nameof(reference));
        var body = new { customer = new { first_name = firstName, last_name = lastName, email, reference } };
        var envelope = await SendAsync<CustomerEnvelope>(HttpMethod.Post, "customers.json", "create customer", body, false, ct).ConfigureAwait(false);
        var customer = envelope?.Customer;
        if (!ValidateCustomer(customer)) throw new MaxioException("create customer");
        return customer!;
    }

    public async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken ct)
    {
        RequireValue(reference, nameof(reference));
        var envelope = await SendAsync<SubscriptionEnvelope>(HttpMethod.Get,
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", "find subscription", null, true, ct).ConfigureAwait(false);
        if (envelope == null) return null;
        var subscription = envelope.Subscription;
        if (!ValidateSubscription(subscription)) throw new MaxioException("find subscription");
        return subscription!;
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(int customerId, string productHandle, string reference, CancellationToken ct)
    {
        if (customerId <= 0) throw new ArgumentOutOfRangeException(nameof(customerId));
        RequireValue(productHandle, nameof(productHandle));
        RequireValue(reference, nameof(reference));
        // A paid subscription with no payment profile needs invoice collection rather
        // than the site's default automatic collection. Maxio uses different enum
        // values for its two invoicing architectures (Collection-Method.yaml).
        var site = await SendAsync<SiteEnvelope>(HttpMethod.Get, "site.json", "read site", null, false, ct).ConfigureAwait(false);
        if (site?.Site?.RelationshipInvoicingEnabled == null) throw new MaxioException("read site");
        var collectionMethod = site.Site.RelationshipInvoicingEnabled.Value ? "remittance" : "invoice";
        var body = new { subscription = new { customer_id = customerId, product_handle = productHandle, reference, payment_collection_method = collectionMethod } };
        var envelope = await SendAsync<SubscriptionEnvelope>(HttpMethod.Post, "subscriptions.json", "create subscription", body, false, ct).ConfigureAwait(false);
        var subscription = envelope?.Subscription;
        if (!ValidateSubscription(subscription)) throw new MaxioException("create subscription");
        return subscription!;
    }

    public Task<IReadOnlyList<MaxioSubscription>> GetSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        if (customerId <= 0) throw new ArgumentOutOfRangeException(nameof(customerId));
        return GetPagesAsync<SubscriptionEnvelope, MaxioSubscription>(
            $"subscriptions.json?customer_id={customerId.ToString(CultureInfo.InvariantCulture)}&", "list subscriptions",
            e => e?.Subscription, ValidateSubscription, s => s.Id, null, ct);
    }

    private async Task<IReadOnlyList<T>> GetPagesAsync<TEnvelope, T>(string path, string operation,
        Func<TEnvelope?, T?> unwrap, Func<T?, bool> validate, Func<T, int> id,
        Func<T, bool>? stop, CancellationToken ct) where TEnvelope : class where T : class
    {
        var result = new List<T>();
        var seenIds = new HashSet<int>();
        for (var page = 1; ; page++)
        {
            var pagePath = path + "page=" + page.ToString(CultureInfo.InvariantCulture) + "&per_page=" + PageSize.ToString(CultureInfo.InvariantCulture);
            var items = await SendAsync<List<TEnvelope?>>(HttpMethod.Get, pagePath, operation, null, false, ct).ConfigureAwait(false);
            if (items == null) throw new MaxioException(operation);
            if (items.Count == 0) return result;
            foreach (var item in items)
            {
                var value = unwrap(item);
                if (!validate(value) || value == null || !seenIds.Add(id(value))) throw new MaxioException(operation);
                if (stop == null)
                    result.Add(value);
                else if (stop(value))
                {
                    result.Add(value);
                    return result;
                }
            }
            if (page == int.MaxValue) throw new MaxioException(operation);
        }
    }

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, string operation, object? body, bool notFoundIsNull, CancellationToken ct) where T : class
    {
        using var request = new HttpRequestMessage(method, new Uri(_baseUrl + path, UriKind.Absolute));
        request.Headers.Authorization = _authorization;
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body != null) request.Content = JsonContent.Create(body);
        try
        {
            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (notFoundIsNull && response.StatusCode == HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode) throw new MaxioException(operation, response.StatusCode);
            try
            {
                await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                var value = await JsonSerializer.DeserializeAsync<T>(stream, cancellationToken: ct).ConfigureAwait(false);
                return value ?? throw new MaxioException(operation, response.StatusCode);
            }
            catch (JsonException)
            {
                throw new MaxioException(operation, response.StatusCode);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new MaxioException(operation);
        }
        catch (HttpRequestException)
        {
            throw new MaxioException(operation);
        }
        catch (IOException)
        {
            throw new MaxioException(operation);
        }
    }

    private static bool ValidateProduct(MaxioProduct? product) => product != null && product.Id > 0 &&
        !string.IsNullOrWhiteSpace(product.Name) && product.Interval > 0 && !string.IsNullOrWhiteSpace(product.IntervalUnit);

    private static bool ValidateCustomer(MaxioCustomer? customer) => customer != null && customer.Id > 0;

    private static bool ValidateSubscription(MaxioSubscription? subscription) => subscription != null && subscription.Id > 0 &&
        !string.IsNullOrWhiteSpace(subscription.State) && ValidateCustomer(subscription.Customer) &&
        (subscription.Product == null || (subscription.Product.Id > 0 && !string.IsNullOrWhiteSpace(subscription.Product.Name)));

    private static void RequireValue(string value, string name)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException("A value is required.", name);
    }

    private static bool ContainsControl(string value)
    {
        foreach (var c in value) if (char.IsControl(c)) return true;
        return false;
    }

    private sealed class SiteEnvelope
    {
        [JsonPropertyName("site")] public Site? Site { get; set; }
    }

    private sealed class Site
    {
        [JsonPropertyName("relationship_invoicing_enabled")] public bool? RelationshipInvoicingEnabled { get; set; }
        [JsonPropertyName("currency")] public string? Currency { get; set; }
    }

    private sealed class ProductEnvelope
    {
        [JsonPropertyName("product")] public MaxioProduct? Product { get; set; }
    }

    private sealed class CustomerEnvelope
    {
        [JsonPropertyName("customer")] public MaxioCustomer? Customer { get; set; }
    }

    private sealed class SubscriptionEnvelope
    {
        [JsonPropertyName("subscription")] public MaxioSubscription? Subscription { get; set; }
    }
}

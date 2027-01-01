using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed class MaxioBillingClient
{
    private const int PageSize = 200;
    private const int MaximumPages = 1000;
    private readonly HttpClient _httpClient;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioBillingClient> _logger;

    public MaxioBillingClient(
        HttpClient httpClient,
        IOptions<MaxioOptions> options,
        ILogger<MaxioBillingClient> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;

        if (string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            throw new InvalidOperationException("Maxio:ApiKey is not configured.");
        }

        if (string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
        {
            throw new InvalidOperationException("Maxio:ProductFamilyHandle is not configured.");
        }

        var baseAddress = ResolveBaseAddress(_options);
        _httpClient.BaseAddress = baseAddress;
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var credentials = Encoding.ASCII.GetBytes($"{_options.ApiKey}:X");
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(credentials));
    }

    public async Task<IReadOnlyList<MaxioProduct>> GetProductsAsync(
        bool includeArchived,
        CancellationToken cancellationToken)
    {
        var products = new List<MaxioProduct>();
        var family = Uri.EscapeDataString($"handle:{_options.ProductFamilyHandle}");

        for (var page = 1; page <= MaximumPages; page++)
        {
            var path = $"product_families/{family}/products.json?per_page={PageSize}&page={page}";
            if (includeArchived)
            {
                path += "&include_archived=true";
            }

            using var document = await GetJsonAsync(path, cancellationToken);
            var pageProducts = ReadItems(document.RootElement)
                .Select(ParseProduct)
                .Where(product => product != null)
                .Cast<MaxioProduct>()
                .ToList();

            products.AddRange(pageProducts);
            if (pageProducts.Count < PageSize)
            {
                return products;
            }
        }

        throw new InvalidOperationException("Maxio returned more product pages than the supported safety limit.");
    }

    public async Task<MaxioSiteSettings> GetSiteSettingsAsync(CancellationToken cancellationToken)
    {
        using var document = await GetJsonAsync("site.json", cancellationToken);
        var site = GetObject(document.RootElement, "site");
        return new MaxioSiteSettings(
            GetString(site, "currency") ?? string.Empty,
            GetBoolean(site, "relationship_invoicing_enabled"));
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(
        string reference,
        CancellationToken cancellationToken)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        using var document = await GetJsonOrNullAsync(path, cancellationToken);
        if (document == null)
        {
            return null;
        }

        return ParseCustomer(GetObject(document.RootElement, "customer"));
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(
        string firstName,
        string lastName,
        string email,
        string reference,
        CancellationToken cancellationToken)
    {
        var body = new Dictionary<string, object>
        {
            ["customer"] = new Dictionary<string, object>
            {
                ["first_name"] = firstName,
                ["last_name"] = lastName,
                ["email"] = email,
                ["reference"] = reference
            }
        };

        using var document = await SendJsonAsync(HttpMethod.Post, "customers.json", body, cancellationToken);
        return ParseCustomer(GetObject(document.RootElement, "customer"));
    }

    public async Task<MaxioSubscription?> ReadSubscriptionByIdAsync(
        int subscriptionId,
        CancellationToken cancellationToken)
    {
        using var document = await GetJsonAsync($"subscriptions/{subscriptionId}.json", cancellationToken);
        return ParseSubscription(GetObject(document.RootElement, "subscription"));
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListSubscriptionsForProductAsync(
        int productId,
        CancellationToken cancellationToken)
    {
        var subscriptions = new List<MaxioSubscription>();
        for (var page = 1; page <= MaximumPages; page++)
        {
            var path = $"subscriptions.json?product={productId}&per_page={PageSize}&page={page}";
            using var document = await GetJsonAsync(path, cancellationToken);
            var pageSubscriptions = ReadItems(document.RootElement)
                .Select(item => ParseSubscription(item))
                .Where(subscription => subscription != null)
                .Cast<MaxioSubscription>()
                .ToList();

            subscriptions.AddRange(pageSubscriptions);
            if (pageSubscriptions.Count < PageSize)
            {
                return subscriptions;
            }
        }

        throw new InvalidOperationException("Maxio returned more subscription pages than the supported safety limit.");
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(
        MaxioProduct product,
        int customerId,
        string subscriptionReference,
        string paymentCollectionMethod,
        CancellationToken cancellationToken)
    {
        var subscription = new Dictionary<string, object>
        {
            ["product_handle"] = product.Handle,
            ["customer_id"] = customerId,
            ["reference"] = subscriptionReference,
            ["payment_collection_method"] = paymentCollectionMethod
        };

        if (!string.IsNullOrWhiteSpace(product.PricePointHandle))
        {
            subscription["product_price_point_handle"] = product.PricePointHandle;
        }

        var body = new Dictionary<string, object> { ["subscription"] = subscription };
        using var document = await SendJsonAsync(HttpMethod.Post, "subscriptions.json", body, cancellationToken);
        return ParseSubscription(GetObject(document.RootElement, "subscription"))
            ?? throw new InvalidOperationException("Maxio returned no subscription after creating one.");
    }

    private async Task<JsonDocument> GetJsonAsync(string path, CancellationToken cancellationToken)
    {
        var document = await GetJsonOrNullAsync(path, cancellationToken);
        if (document == null)
        {
            throw new MaxioBillingException(HttpStatusCode.NotFound);
        }

        return document;
    }

    private async Task<JsonDocument?> GetJsonOrNullAsync(string path, CancellationToken cancellationToken)
    {
        using var request = CreateRequest(HttpMethod.Get, path);
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        return await ReadResponseAsync(response, path, cancellationToken);
    }

    private async Task<JsonDocument> SendJsonAsync(
        HttpMethod method,
        string path,
        object body,
        CancellationToken cancellationToken)
    {
        using var request = CreateRequest(method, path);
        request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        return await ReadResponseAsync(response, path, cancellationToken);
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string path)
    {
        var baseAddress = _httpClient.BaseAddress!;
        var baseText = baseAddress.AbsoluteUri.EndsWith("/", StringComparison.Ordinal)
            ? baseAddress.AbsoluteUri
            : baseAddress.AbsoluteUri + "/";
        return new HttpRequestMessage(method, new Uri(new Uri(baseText, UriKind.Absolute), path));
    }

    private async Task<JsonDocument> ReadResponseAsync(
        HttpResponseMessage response,
        string path,
        CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning(
                "Maxio Billing API request to {Operation} returned HTTP {StatusCode}.",
                path.Split('?', 2)[0],
                (int)response.StatusCode);
            throw new MaxioBillingException(response.StatusCode);
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
    }

    private static Uri ResolveBaseAddress(MaxioOptions options)
    {
        string baseAddress;
        if (!string.IsNullOrWhiteSpace(options.BaseUrl))
        {
            baseAddress = options.BaseUrl;
        }
        else
        {
            if (string.IsNullOrWhiteSpace(options.Subdomain)
                || options.Subdomain.Any(character => !char.IsAsciiLetterOrDigit(character) && character != '-'))
            {
                throw new InvalidOperationException("Maxio:Subdomain is not configured correctly.");
            }

            baseAddress = $"https://{options.Subdomain}.chargify.com";
        }

        if (!Uri.TryCreate(baseAddress, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute HTTPS address.");
        }

        return uri;
    }

    private static IEnumerable<JsonElement> ReadItems(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in root.EnumerateArray())
            {
                yield return UnwrapItem(item);
            }

            yield break;
        }

        if (root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("items", out var items)
            && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray())
            {
                yield return UnwrapItem(item);
            }
        }
    }

    private static JsonElement UnwrapItem(JsonElement item)
    {
        if (item.ValueKind == JsonValueKind.Object)
        {
            if (item.TryGetProperty("product", out var product))
            {
                return product;
            }

            if (item.TryGetProperty("subscription", out var subscription))
            {
                return subscription;
            }
        }

        return item;
    }

    private static MaxioProduct? ParseProduct(JsonElement product)
    {
        var handle = GetString(product, "handle");
        if (string.IsNullOrWhiteSpace(handle))
        {
            return null;
        }

        return new MaxioProduct(
            GetInt32(product, "id"),
            handle,
            GetString(product, "name") ?? handle,
            GetString(product, "description"),
            GetInt64(product, "price_in_cents"),
            GetInt32(product, "interval"),
            GetString(product, "interval_unit") ?? string.Empty,
            GetString(product, "product_price_point_handle"),
            GetBoolean(product, "require_credit_card"));
    }

    private static MaxioCustomer ParseCustomer(JsonElement customer)
    {
        return new MaxioCustomer(
            GetInt32(customer, "id"),
            GetString(customer, "reference") ?? string.Empty,
            GetString(customer, "email") ?? string.Empty);
    }

    private static MaxioSubscription? ParseSubscription(JsonElement subscription)
    {
        if (subscription.ValueKind != JsonValueKind.Object || !HasProperty(subscription, "id"))
        {
            return null;
        }

        var customer = GetObject(subscription, "customer");
        var product = GetObject(subscription, "product");
        return new MaxioSubscription(
            GetInt32(subscription, "id"),
            GetInt32(customer, "id", GetInt32(subscription, "customer_id")),
            GetString(customer, "reference") ?? string.Empty,
            GetString(subscription, "reference") ?? string.Empty,
            GetString(product, "handle") ?? string.Empty,
            GetString(product, "name") ?? string.Empty,
            GetInt64(subscription, "product_price_in_cents", GetInt64(product, "price_in_cents")),
            GetString(product, "product_price_point_handle"),
            GetString(subscription, "state") ?? string.Empty,
            GetDate(subscription, "current_period_ends_at"),
            GetDate(subscription, "next_assessment_at"),
            GetDate(subscription, "created_at"));
    }

    private static JsonElement GetObject(JsonElement element, string name)
    {
        return element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.Object
                ? value
                : default;
    }

    private static bool HasProperty(JsonElement element, string name)
    {
        return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out _);
    }

    private static string? GetString(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value))
        {
            return null;
        }

        return value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : value.ValueKind == JsonValueKind.Number
                ? value.GetRawText()
                : null;
    }

    private static int GetInt32(JsonElement element, string name, int fallback = 0)
    {
        return element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(name, out var value)
            && value.TryGetInt32(out var result)
                ? result
                : fallback;
    }

    private static long GetInt64(JsonElement element, string name, long fallback = 0)
    {
        return element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(name, out var value)
            && value.TryGetInt64(out var result)
                ? result
                : fallback;
    }

    private static bool GetBoolean(JsonElement element, string name)
    {
        return element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.True;
    }

    private static DateTimeOffset? GetDate(JsonElement element, string name)
    {
        var value = GetString(element, name);
        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date)
            ? date
            : null;
    }
}

public sealed record MaxioProduct(
    int Id,
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int Interval,
    string IntervalUnit,
    string? PricePointHandle,
    bool RequiresPaymentMethod);

public sealed record MaxioCustomer(int Id, string Reference, string Email);

public sealed record MaxioSiteSettings(string Currency, bool RelationshipInvoicingEnabled);

public sealed record MaxioSubscription(
    int Id,
    int CustomerId,
    string CustomerReference,
    string Reference,
    string ProductHandle,
    string ProductName,
    long PriceInCents,
    string? PricePointHandle,
    string State,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CreatedAt);

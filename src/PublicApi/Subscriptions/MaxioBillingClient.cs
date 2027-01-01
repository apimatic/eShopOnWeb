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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioBillingClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _httpClient;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioBillingClient> _logger;

    public MaxioBillingClient(HttpClient httpClient, IOptions<MaxioSettings> settings, ILogger<MaxioBillingClient> logger)
    {
        _httpClient = httpClient;
        _settings = settings.Value;
        _logger = logger;

        if (string.IsNullOrWhiteSpace(_settings.ApiKey) ||
            string.IsNullOrWhiteSpace(_settings.Subdomain) ||
            string.IsNullOrWhiteSpace(_settings.ProductFamilyHandle))
        {
            throw new InvalidOperationException("Maxio:ApiKey, Maxio:Subdomain, and Maxio:ProductFamilyHandle must be configured.");
        }

        var baseUrl = string.IsNullOrWhiteSpace(_settings.BaseUrl)
            ? $"https://{_settings.Subdomain}.chargify.com"
            : _settings.BaseUrl;
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseAddress) || baseAddress.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute HTTPS URL.");
        }

        _httpClient.BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/", UriKind.Absolute);
        _httpClient.Timeout = TimeSpan.FromSeconds(30);
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_settings.ApiKey}:x"));
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
    }

    public async Task<IReadOnlyList<MaxioProduct>> GetProductsAsync(CancellationToken cancellationToken)
    {
        var result = new List<MaxioProduct>();
        var family = "handle:" + Uri.EscapeDataString(_settings.ProductFamilyHandle);

        for (var page = 1; ; page++)
        {
            using var document = await GetJsonAsync(
                $"product_families/{family}/products.json?per_page=200&page={page}", cancellationToken);

            var count = 0;
            foreach (var item in EnumerateProductItems(document.RootElement))
            {
                count++;
                var product = item.ValueKind == JsonValueKind.Object && item.TryGetProperty("product", out var productValue)
                    ? productValue
                    : item;
                if (product.TryGetProperty("archived_at", out var archivedAt) && archivedAt.ValueKind != JsonValueKind.Null)
                {
                    continue;
                }

                var handle = ReadString(product, "handle");
                var interval = ReadInt32(product, "interval");
                var intervalUnit = ReadString(product, "interval_unit");
                if (string.IsNullOrWhiteSpace(handle) || interval <= 0 || string.IsNullOrWhiteSpace(intervalUnit))
                {
                    continue;
                }

                result.Add(new MaxioProduct(
                    handle,
                    ReadString(product, "name") ?? handle,
                    ReadString(product, "description"),
                    ReadInt64(product, "price_in_cents"),
                    interval,
                    intervalUnit,
                    ReadBoolean(product, "require_credit_card", defaultValue: true),
                    ReadString(product, "product_price_point_handle")));
            }

            if (count < 200)
            {
                return result;
            }
        }
    }

    private static IEnumerable<JsonElement> EnumerateProductItems(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in root.EnumerateArray())
            {
                yield return item;
            }

            yield break;
        }

        if (!root.TryGetProperty("items", out var items))
        {
            throw new JsonException("Maxio product list response did not include items.");
        }

        if (items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray())
            {
                yield return item;
            }

            yield break;
        }

        if (items.ValueKind == JsonValueKind.Object && items.TryGetProperty("product", out var products))
        {
            if (products.ValueKind == JsonValueKind.Array)
            {
                foreach (var product in products.EnumerateArray())
                {
                    yield return product;
                }
            }
            else
            {
                yield return products;
            }

            yield break;
        }

        throw new JsonException("Maxio product list response had an unsupported items shape.");
    }

    public async Task<string> GetSiteCurrencyAsync(CancellationToken cancellationToken)
    {
        return (await GetSiteInformationAsync(cancellationToken)).Currency;
    }

    public async Task<MaxioSiteInformation> GetSiteInformationAsync(CancellationToken cancellationToken)
    {
        using var document = await GetJsonAsync("site.json", cancellationToken);
        var site = document.RootElement.GetProperty("site");
        var currency = ReadString(site, "currency")
            ?? throw new InvalidOperationException("Maxio did not return a site currency.");
        var relationshipInvoicingEnabled = ReadBoolean(site, "relationship_invoicing_enabled");
        return new MaxioSiteInformation(currency, relationshipInvoicingEnabled);
    }

    public async Task<int?> FindCustomerIdByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        using var document = await GetJsonOrNotFoundAsync(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);
        if (document is null)
        {
            return null;
        }

        return ReadInt32(document.RootElement.GetProperty("customer"), "id");
    }

    public async Task<int> CreateCustomerAsync(
        string reference,
        string email,
        string firstName,
        CancellationToken cancellationToken)
    {
        using var document = await SendJsonAsync(
            HttpMethod.Post,
            "customers.json",
            new
            {
                customer = new
                {
                    first_name = firstName,
                    last_name = "Subscriber",
                    email,
                    reference
                }
            },
            cancellationToken);

        return ReadInt32(document.RootElement.GetProperty("customer"), "id");
    }

    public async Task<MaxioSubscriptionSnapshot?> FindSubscriptionByReferenceAsync(
        string reference,
        CancellationToken cancellationToken)
    {
        using var document = await GetJsonOrNotFoundAsync(
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);
        return document is null ? null : ReadSubscription(document.RootElement.GetProperty("subscription"));
    }

    public async Task<MaxioSubscriptionSnapshot> CreateSubscriptionAsync(
        string productHandle,
        int customerId,
        string reference,
        CancellationToken cancellationToken)
    {
        var site = await GetSiteInformationAsync(cancellationToken);
        var paymentCollectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice";
        using var document = await SendJsonAsync(
            HttpMethod.Post,
            "subscriptions.json",
            new
            {
                subscription = new
                {
                    product_handle = productHandle,
                    customer_id = customerId,
                    reference,
                    payment_collection_method = paymentCollectionMethod
                }
            },
            cancellationToken);

        return ReadSubscription(document.RootElement.GetProperty("subscription"));
    }

    public async Task<IReadOnlyList<MaxioSubscriptionSnapshot>> GetCustomerSubscriptionsAsync(
        int customerId,
        CancellationToken cancellationToken)
    {
        using var document = await GetJsonAsync($"customers/{customerId}/subscriptions.json", cancellationToken);
        var result = new List<MaxioSubscriptionSnapshot>();
        foreach (var item in EnumerateSubscriptionItems(document.RootElement))
        {
            var subscription = item.ValueKind == JsonValueKind.Object && item.TryGetProperty("subscription", out var wrapped)
                ? wrapped
                : item;
            var snapshot = ReadSubscription(subscription);
            if (string.Equals(snapshot.ProductFamilyHandle, _settings.ProductFamilyHandle, StringComparison.Ordinal))
            {
                result.Add(snapshot);
            }
        }

        return result;
    }

    private static IEnumerable<JsonElement> EnumerateSubscriptionItems(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in root.EnumerateArray())
            {
                yield return item;
            }

            yield break;
        }

        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("items", out var items) &&
            items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray())
            {
                yield return item;
            }

            yield break;
        }

        throw new JsonException("Maxio customer subscription list response had an unsupported shape.");
    }

    private async Task<JsonDocument> GetJsonAsync(string path, CancellationToken cancellationToken)
    {
        var document = await GetJsonOrNotFoundAsync(path, cancellationToken);
        return document ?? throw new MaxioApiException(HttpStatusCode.NotFound);
    }

    private async Task<JsonDocument?> GetJsonOrNotFoundAsync(string path, CancellationToken cancellationToken)
    {
        using var response = await _httpClient.GetAsync(path, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        EnsureSuccess(response);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
    }

    private async Task<JsonDocument> SendJsonAsync(
        HttpMethod method,
        string path,
        object body,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path)
        {
            Content = JsonContent.Create(body, options: JsonOptions)
        };
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        EnsureSuccess(response);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
    }

    private void EnsureSuccess(HttpResponseMessage response)
    {
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("Maxio Billing API returned HTTP {StatusCode} for {Method}.",
                (int)response.StatusCode, response.RequestMessage?.Method.Method ?? "unknown");
            throw new MaxioApiException(response.StatusCode);
        }
    }

    private static MaxioSubscriptionSnapshot ReadSubscription(JsonElement subscription)
    {
        var product = subscription.TryGetProperty("product", out var productValue) && productValue.ValueKind == JsonValueKind.Object
            ? productValue
            : default;
        var productFamily = product.ValueKind == JsonValueKind.Object &&
                            product.TryGetProperty("product_family", out var productFamilyValue) &&
                            productFamilyValue.ValueKind == JsonValueKind.Object
            ? productFamilyValue
            : default;
        var nextBillingAt = subscription.TryGetProperty("current_period_ends_at", out var currentPeriodEndsAt) &&
                            currentPeriodEndsAt.ValueKind == JsonValueKind.String &&
                            currentPeriodEndsAt.TryGetDateTimeOffset(out var parsedDate)
            ? parsedDate
            : (DateTimeOffset?)null;

        return new MaxioSubscriptionSnapshot(
            ReadInt32(subscription, "id"),
            ReadString(subscription, "state") ?? "unknown",
            ReadString(product, "handle") ?? string.Empty,
            ReadString(product, "name") ?? "Subscription",
            ReadString(productFamily, "handle"),
            ReadInt64(subscription, "product_price_in_cents"),
            ReadInt32(product, "interval"),
            ReadString(product, "interval_unit") ?? string.Empty,
            nextBillingAt);
    }

    private static string? ReadString(JsonElement element, string name)
    {
        return element.ValueKind == JsonValueKind.Object &&
               element.TryGetProperty(name, out var value) &&
               value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static int ReadInt32(JsonElement element, string name)
    {
        return element.ValueKind == JsonValueKind.Object &&
               element.TryGetProperty(name, out var value) &&
               value.TryGetInt32(out var result)
            ? result
            : 0;
    }

    private static long ReadInt64(JsonElement element, string name)
    {
        return element.ValueKind == JsonValueKind.Object &&
               element.TryGetProperty(name, out var value) &&
               value.TryGetInt64(out var result)
            ? result
            : 0;
    }

    private static bool ReadBoolean(JsonElement element, string name, bool defaultValue = false)
    {
        if (element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(name, out var value) &&
            (value.ValueKind == JsonValueKind.True || value.ValueKind == JsonValueKind.False))
        {
            return value.ValueKind == JsonValueKind.True;
        }

        return defaultValue;
    }
}

public sealed record MaxioProduct(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int Interval,
    string IntervalUnit,
    bool RequiresPaymentMethod,
    string? PricePointHandle);

public sealed record MaxioSubscriptionSnapshot(
    int Id,
    string State,
    string ProductHandle,
    string ProductName,
    string? ProductFamilyHandle,
    long PriceInCents,
    int Interval,
    string IntervalUnit,
    DateTimeOffset? NextBillingAt);

public sealed record MaxioSiteInformation(string Currency, bool RelationshipInvoicingEnabled);

public sealed class MaxioApiException : Exception
{
    public MaxioApiException(HttpStatusCode statusCode)
        : base("The Maxio Billing API returned an unsuccessful status code.")
    {
        StatusCode = statusCode;
    }

    public HttpStatusCode StatusCode { get; }
}

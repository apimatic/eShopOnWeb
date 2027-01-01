using System;
using System.Collections.Generic;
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
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public interface IMaxioBillingClient
{
    Task<IReadOnlyList<MaxioProduct>> GetPlansAsync(CancellationToken cancellationToken);
    Task<string?> GetCurrencyAsync(CancellationToken cancellationToken);
    Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken);
    Task<MaxioCustomer> EnsureCustomerAsync(ApplicationUser user, CancellationToken cancellationToken);
    Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken);
    Task<MaxioSubscription> CreateSubscriptionAsync(int customerId, string productHandle, string reference, CancellationToken cancellationToken);
    Task<IReadOnlyList<MaxioSubscription>> GetCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken);
}

public sealed class MaxioBillingClient : IMaxioBillingClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioBillingClient> _logger;
    private readonly Uri _baseUri;
    private MaxioSite? _site;

    public MaxioBillingClient(HttpClient httpClient, IOptions<MaxioOptions> options, ILogger<MaxioBillingClient> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;

        var baseUrl = string.IsNullOrWhiteSpace(_options.BaseUrl)
            ? $"https://{_options.Subdomain}.chargify.com/"
            : _options.BaseUrl;

        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var parsedBaseUri) || parsedBaseUri.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute HTTPS URL.");
        }
        _baseUri = parsedBaseUri;

        var auth = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ApiKey}:x"));
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", auth);
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public async Task<IReadOnlyList<MaxioProduct>> GetPlansAsync(CancellationToken cancellationToken)
    {
        var family = Uri.EscapeDataString($"handle:{_options.ProductFamilyHandle}");
        var result = new List<MaxioProduct>();
        for (var page = 1; ; page++)
        {
            using var document = await SendJsonAsync(
                HttpMethod.Get,
                $"product_families/{family}/products.json?per_page=200&page={page}&include_archived=false",
                body: null,
                allowNotFound: false,
                cancellationToken);

            var items = GetCollectionItems(document!.RootElement).ToArray();
            foreach (var item in items)
            {
                var product = Unwrap(item, "product");
                var plan = product.Deserialize<MaxioProduct>(JsonOptions);
                if (plan is not null && !plan.ArchivedAt.HasValue && !string.IsNullOrWhiteSpace(plan.Handle))
                {
                    result.Add(plan);
                }
            }

            if (items.Length < 200)
            {
                return result;
            }
        }
    }

    public async Task<string?> GetCurrencyAsync(CancellationToken cancellationToken)
    {
        var site = await GetSiteAsync(cancellationToken);
        return site.Currency;
    }

    private async Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken)
    {
        if (_site is not null)
        {
            return _site;
        }

        using var document = await SendJsonAsync(HttpMethod.Get, "site.json", null, false, cancellationToken);
        var site = Unwrap(document!.RootElement, "site").Deserialize<MaxioSite>(JsonOptions);
        if (site?.Test != true)
        {
            _logger.LogCritical("Configured Maxio site did not identify itself as a test site; subscription operations are disabled.");
            throw new MaxioApiException(HttpStatusCode.BadGateway);
        }

        _site = site;
        return site;
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var query = Uri.EscapeDataString(reference);
        using var document = await SendJsonAsync(
            HttpMethod.Get,
            $"customers/lookup.json?reference={query}",
            body: null,
            allowNotFound: true,
            cancellationToken);

        return document is null
            ? null
            : Unwrap(document.RootElement, "customer").Deserialize<MaxioCustomer>(JsonOptions);
    }

    public async Task<MaxioCustomer> EnsureCustomerAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        var email = user.Email;
        if (string.IsNullOrWhiteSpace(email))
        {
            throw new InvalidOperationException("The signed-in account must have an email address to subscribe.");
        }

        var existing = await FindCustomerByReferenceAsync(user.Id, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var localPart = email.Split('@', 2)[0];
        var createRequest = new
        {
            customer = new
            {
                first_name = string.IsNullOrWhiteSpace(localPart) ? "Subscriber" : localPart,
                last_name = "Subscriber",
                email,
                reference = user.Id
            }
        };

        try
        {
            using var document = await SendJsonAsync(HttpMethod.Post, "customers.json", createRequest, false, cancellationToken);
            return Unwrap(document!.RootElement, "customer").Deserialize<MaxioCustomer>(JsonOptions)
                ?? throw new InvalidOperationException("Maxio returned an empty customer response.");
        }
        catch (Exception exception) when (CanRecoverCreate(exception, cancellationToken))
        {
            // Customer references are unique in Maxio. A concurrent request may have won
            // the create; looking up the reference recovers that result safely.
            var customer = await FindCustomerByReferenceAsync(user.Id, cancellationToken);
            if (customer is not null)
            {
                return customer;
            }

            throw;
        }
    }

    public async Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var query = Uri.EscapeDataString(reference);
        using var document = await SendJsonAsync(
            HttpMethod.Get,
            $"subscriptions/lookup.json?reference={query}",
            body: null,
            allowNotFound: true,
            cancellationToken);

        return document is null
            ? null
            : Unwrap(document.RootElement, "subscription").Deserialize<MaxioSubscription>(JsonOptions);
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(
        int customerId,
        string productHandle,
        string reference,
        CancellationToken cancellationToken)
    {
        var site = await GetSiteAsync(cancellationToken);
        var createRequest = new
        {
            subscription = new
            {
                customer_id = customerId,
                product_handle = productHandle,
                reference,
                payment_collection_method = site.RelationshipInvoicingEnabled ? "remittance" : "invoice"
            }
        };

        using var document = await SendJsonAsync(HttpMethod.Post, "subscriptions.json", createRequest, false, cancellationToken);
        return Unwrap(document!.RootElement, "subscription").Deserialize<MaxioSubscription>(JsonOptions)
            ?? throw new InvalidOperationException("Maxio returned an empty subscription response.");
    }

    public async Task<IReadOnlyList<MaxioSubscription>> GetCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken)
    {
        using var document = await SendJsonAsync(
            HttpMethod.Get,
            $"customers/{customerId}/subscriptions.json",
            body: null,
            allowNotFound: false,
            cancellationToken);

        var result = new List<MaxioSubscription>();
        foreach (var item in GetCollectionItems(document!.RootElement))
        {
            var subscription = Unwrap(item, "subscription").Deserialize<MaxioSubscription>(JsonOptions);
            if (subscription is not null)
            {
                result.Add(subscription);
            }
        }

        return result;
    }

    private async Task<JsonDocument?> SendJsonAsync(
        HttpMethod method,
        string relativePath,
        object? body,
        bool allowNotFound,
        CancellationToken cancellationToken)
    {
        var uri = new Uri($"{_baseUri.AbsoluteUri.TrimEnd('/')}/{relativePath.TrimStart('/')}", UriKind.Absolute);
        using var request = new HttpRequestMessage(method, uri);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: JsonOptions);
        }

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        catch (HttpRequestException exception)
        {
            _logger.LogWarning(exception, "A Maxio Billing API request could not be completed.");
            throw new MaxioApiException(HttpStatusCode.BadGateway);
        }
        catch (TaskCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(exception, "A Maxio Billing API request timed out.");
            throw new MaxioApiException(HttpStatusCode.GatewayTimeout);
        }

        using (response)
        {
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Maxio Billing API returned HTTP {StatusCode} for {Method} {Resource}.",
                    (int)response.StatusCode, method.Method, relativePath.Split('?', 2)[0]);
                throw new MaxioApiException(response.StatusCode);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        }
    }

    private static bool CanRecoverCreate(Exception exception, CancellationToken cancellationToken) =>
        exception is MaxioApiException or HttpRequestException ||
        (exception is TaskCanceledException && !cancellationToken.IsCancellationRequested);

    private static IEnumerable<JsonElement> GetCollectionItems(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Array)
        {
            return root.EnumerateArray().ToArray();
        }

        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            return items.EnumerateArray().ToArray();
        }

        return Array.Empty<JsonElement>();
    }

    private static JsonElement Unwrap(JsonElement element, string propertyName) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(propertyName, out var wrapped)
            ? wrapped
            : element;
}

public sealed class MaxioProduct
{
    [JsonPropertyName("id")]
    public int Id { get; set; }

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("handle")]
    public string? Handle { get; set; }

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("price_in_cents")]
    public long PriceInCents { get; set; }

    [JsonPropertyName("interval")]
    public int Interval { get; set; }

    [JsonPropertyName("interval_unit")]
    public string IntervalUnit { get; set; } = string.Empty;

    [JsonPropertyName("archived_at")]
    public DateTimeOffset? ArchivedAt { get; set; }

    [JsonPropertyName("product_family")]
    public MaxioProductFamily? ProductFamily { get; set; }
}

public sealed class MaxioProductFamily
{
    [JsonPropertyName("handle")]
    public string? Handle { get; set; }
}

public sealed class MaxioSite
{
    [JsonPropertyName("currency")]
    public string? Currency { get; set; }

    [JsonPropertyName("test")]
    public bool Test { get; set; }

    [JsonPropertyName("relationship_invoicing_enabled")]
    public bool RelationshipInvoicingEnabled { get; set; }
}

public sealed class MaxioCustomer
{
    [JsonPropertyName("id")]
    public int Id { get; set; }

    [JsonPropertyName("reference")]
    public string? Reference { get; set; }
}

public sealed class MaxioSubscription
{
    [JsonPropertyName("id")]
    public int Id { get; set; }

    [JsonPropertyName("state")]
    public string State { get; set; } = string.Empty;

    [JsonPropertyName("product_price_in_cents")]
    public long? ProductPriceInCents { get; set; }

    [JsonPropertyName("next_assessment_at")]
    public DateTimeOffset? NextAssessmentAt { get; set; }

    [JsonPropertyName("current_period_ends_at")]
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }

    [JsonPropertyName("created_at")]
    public DateTimeOffset CreatedAt { get; set; }

    [JsonPropertyName("product")]
    public MaxioProduct? Product { get; set; }
}

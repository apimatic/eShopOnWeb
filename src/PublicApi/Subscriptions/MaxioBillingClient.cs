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
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioBillingClient
{
    private const int PageSize = 200;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly ILogger<MaxioBillingClient> _logger;
    private readonly string _productFamilyHandle;

    public MaxioBillingClient(
        HttpClient httpClient,
        IOptions<MaxioOptions> options,
        IConfiguration configuration,
        ILogger<MaxioBillingClient> logger)
    {
        var settings = options.Value;
        _httpClient = httpClient;
        _logger = logger;
        _productFamilyHandle = settings.ProductFamilyHandle;
        _httpClient.BaseAddress = ResolveBaseAddress(settings, configuration["MAXIO_ENVIRONMENT"]);
        _httpClient.Timeout = TimeSpan.FromSeconds(30);
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{settings.ApiKey}:X"));
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
    }

    public async Task<IReadOnlyList<MaxioProduct>> GetSubscriptionPlansAsync(CancellationToken cancellationToken)
    {
        var products = new List<MaxioProduct>();
        var family = Uri.EscapeDataString($"handle:{_productFamilyHandle}");

        for (var page = 1; ; page++)
        {
            var path = $"product_families/{family}/products.json?per_page={PageSize}&page={page}";
            var pageItems = await GetAsync<List<ProductResponse>>(path, cancellationToken);
            var pageProducts = pageItems
                .Select(item => item.Product)
                .Where(product => product is not null)
                .Cast<MaxioProduct>()
                .Where(product => product.ArchivedAt is null && !product.RequireCreditCard)
                .ToList();

            products.AddRange(pageProducts);
            if (pageItems.Count < PageSize)
            {
                return products;
            }
        }
    }

    public async Task<string> GetCurrencyAsync(CancellationToken cancellationToken)
    {
        var site = await GetAsync<SiteResponse>("site.json", cancellationToken);
        if (string.IsNullOrWhiteSpace(site.Site?.Currency))
        {
            throw new InvalidOperationException("Maxio site did not return a currency.");
        }

        return site.Site.Currency;
    }

    public async Task<string> GetNonAutomaticCollectionMethodAsync(CancellationToken cancellationToken)
    {
        var site = await GetAsync<SiteResponse>("site.json", cancellationToken);
        return site.Site?.RelationshipInvoicingEnabled == true ? "remittance" : "invoice";
    }

    public async Task<MaxioCustomer?> GetCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        using var response = await _httpClient.GetAsync(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}",
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, "customer lookup", cancellationToken);
        var envelope = await response.Content.ReadFromJsonAsync<CustomerResponse>(JsonOptions, cancellationToken);
        return envelope?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(
        string firstName,
        string lastName,
        string email,
        string reference,
        CancellationToken cancellationToken)
    {
        using var response = await _httpClient.PostAsJsonAsync(
            "customers.json",
            new
            {
                customer = new
                {
                    first_name = firstName,
                    last_name = lastName,
                    email,
                    reference
                }
            },
            JsonOptions,
            cancellationToken);

        await EnsureSuccessAsync(response, "customer creation", cancellationToken);
        var envelope = await response.Content.ReadFromJsonAsync<CustomerResponse>(JsonOptions, cancellationToken);
        return envelope?.Customer ?? throw new JsonException("Maxio did not return the created customer.");
    }

    public async Task<IReadOnlyList<MaxioSubscription>> GetCustomerSubscriptionsAsync(
        long customerId,
        CancellationToken cancellationToken)
    {
        var subscriptions = await GetAsync<List<SubscriptionResponse>>(
            $"customers/{customerId}/subscriptions.json",
            cancellationToken);

        return subscriptions
            .Select(item => item.Subscription)
            .Where(subscription => subscription is not null)
            .Cast<MaxioSubscription>()
            .ToList();
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(
        long customerId,
        string productHandle,
        string reference,
        string paymentCollectionMethod,
        CancellationToken cancellationToken)
    {
        using var response = await _httpClient.PostAsJsonAsync(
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
            JsonOptions,
            cancellationToken);

        await EnsureSuccessAsync(response, "subscription creation", cancellationToken);
        var envelope = await response.Content.ReadFromJsonAsync<SubscriptionResponse>(JsonOptions, cancellationToken);
        return envelope?.Subscription ?? throw new JsonException("Maxio did not return the created subscription.");
    }

    private async Task<T> GetAsync<T>(string path, CancellationToken cancellationToken)
    {
        using var response = await _httpClient.GetAsync(path, cancellationToken);
        await EnsureSuccessAsync(response, path, cancellationToken);

        return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken)
            ?? throw new JsonException("Maxio returned an empty JSON response.");
    }

    private async Task EnsureSuccessAsync(HttpResponseMessage response, string operation, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var errorBody = await response.Content.ReadAsStringAsync(cancellationToken);
        _logger.LogWarning("Maxio Billing API returned HTTP {StatusCode} during {Operation}.",
            (int)response.StatusCode, operation);
        throw new MaxioApiException(response.StatusCode, ParseErrorMessages(errorBody));
    }

    private static IReadOnlyList<string> ParseErrorMessages(string responseBody)
    {
        try
        {
            using var document = JsonDocument.Parse(responseBody);
            if (!document.RootElement.TryGetProperty("errors", out var errors))
            {
                return Array.Empty<string>();
            }

            var messages = new List<string>();
            if (errors.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in errors.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                    {
                        messages.Add(item.GetString()!);
                    }
                }
            }
            else if (errors.ValueKind == JsonValueKind.Object)
            {
                foreach (var field in errors.EnumerateObject())
                {
                    if (field.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(field.Value.GetString()))
                    {
                        messages.Add($"{field.Name}: {field.Value.GetString()}");
                    }
                    else if (field.Value.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in field.Value.EnumerateArray())
                        {
                            if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                            {
                                messages.Add($"{field.Name}: {item.GetString()}");
                            }
                        }
                    }
                }
            }

            return messages;
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }

    private static Uri ResolveBaseAddress(MaxioOptions options, string? environment)
    {
        if (!string.IsNullOrWhiteSpace(options.BaseUrl))
        {
            var overrideUrl = options.BaseUrl.EndsWith("/", StringComparison.Ordinal)
                ? options.BaseUrl
                : options.BaseUrl + "/";
            return new Uri(overrideUrl, UriKind.Absolute);
        }

        var apiDomain = environment?.Trim().ToUpperInvariant() switch
        {
            null or "" or "US" => "chargify.com",
            "EU" => "ebilling.maxio.com",
            _ => throw new InvalidOperationException("Set Maxio:BaseUrl for this Maxio environment.")
        };

        return new Uri($"https://{options.Subdomain}.{apiDomain}/", UriKind.Absolute);
    }

    private sealed class ProductResponse
    {
        [JsonPropertyName("product")]
        public MaxioProduct? Product { get; set; }
    }

    private sealed class CustomerResponse
    {
        [JsonPropertyName("customer")]
        public MaxioCustomer? Customer { get; set; }
    }

    private sealed class SubscriptionResponse
    {
        [JsonPropertyName("subscription")]
        public MaxioSubscription? Subscription { get; set; }
    }

    private sealed class SiteResponse
    {
        [JsonPropertyName("site")]
        public MaxioSite? Site { get; set; }
    }
}

public sealed class MaxioProduct
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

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

    [JsonPropertyName("require_credit_card")]
    public bool RequireCreditCard { get; set; }
}

public sealed class MaxioCustomer
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("reference")]
    public string? Reference { get; set; }
}

public sealed class MaxioSubscription
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("reference")]
    public string? Reference { get; set; }

    [JsonPropertyName("state")]
    public string State { get; set; } = string.Empty;

    [JsonPropertyName("product_price_in_cents")]
    public long? ProductPriceInCents { get; set; }

    [JsonPropertyName("current_period_ends_at")]
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }

    [JsonPropertyName("next_assessment_at")]
    public DateTimeOffset? NextAssessmentAt { get; set; }

    [JsonPropertyName("product")]
    public MaxioSubscriptionProduct? Product { get; set; }
}

public sealed class MaxioSubscriptionProduct
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("handle")]
    public string? Handle { get; set; }

    [JsonPropertyName("price_in_cents")]
    public long PriceInCents { get; set; }

    [JsonPropertyName("interval")]
    public int Interval { get; set; }

    [JsonPropertyName("interval_unit")]
    public string IntervalUnit { get; set; } = string.Empty;
}

public sealed class MaxioSite
{
    [JsonPropertyName("currency")]
    public string? Currency { get; set; }

    [JsonPropertyName("relationship_invoicing_enabled")]
    public bool RelationshipInvoicingEnabled { get; set; }
}

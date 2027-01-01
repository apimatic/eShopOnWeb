using System;
using System.Collections.Generic;
using System.Linq;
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

namespace Microsoft.eShopWeb.PublicApi;

public sealed class MaxioBillingClient
{
    private const int PageSize = 200;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioBillingClient> _logger;

    public MaxioBillingClient(HttpClient httpClient, IOptions<MaxioOptions> options, ILogger<MaxioBillingClient> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;
        _httpClient.BaseAddress = _options.GetBaseAddress();
    }

    public async Task<IReadOnlyList<MaxioProduct>> GetProductsAsync(CancellationToken cancellationToken)
    {
        var products = new List<MaxioProduct>();
        var familyHandle = Uri.EscapeDataString(_options.ProductFamilyHandle);

        for (var page = 1; ; page++)
        {
            var path = $"product_families/handle:{familyHandle}/products.json?per_page={PageSize}&page={page}";
            var result = await SendAsync<JsonElement>(HttpMethod.Get, path, null, false, cancellationToken);
            var pageItems = ReadCollectionItems(result);

            foreach (var item in pageItems)
            {
                var productElement = item.TryGetProperty("product", out var wrappedProduct) ? wrappedProduct : item;
                if (productElement.ValueKind == JsonValueKind.Object)
                {
                    var product = productElement.Deserialize<MaxioProduct>(JsonOptions);
                    if (product is not null)
                    {
                        products.Add(product);
                    }
                }
            }

            _logger.LogDebug("Maxio product-family response had JSON kind {JsonKind}, {ItemCount} items, and {ProductCount} product records so far.",
                result.ValueKind,
                pageItems.Count,
                products.Count);

            if (pageItems.Count < PageSize)
            {
                return products;
            }
        }
    }

    public async Task<string> GetCurrencyAsync(CancellationToken cancellationToken)
    {
        var site = await GetSiteAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(site.Currency))
        {
            throw new MaxioApiException(HttpStatusCode.BadGateway, "Maxio did not return a site currency.");
        }

        return site.Currency;
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var result = await SendAsync<MaxioCustomerResponse>(HttpMethod.Get, path, null, true, cancellationToken);
        return result?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(string email, string reference, CancellationToken cancellationToken)
    {
        var localPart = email.Split('@')[0];
        var payload = new
        {
            customer = new
            {
                first_name = string.IsNullOrWhiteSpace(localPart) ? "eShop" : localPart,
                last_name = "Customer",
                email,
                reference
            },
            uniqueness_token = CreateDeterministicToken($"customer:{reference}")
        };

        var result = await SendAsync<MaxioCustomerResponse>(HttpMethod.Post, "customers.json", payload, false, cancellationToken);
        return result?.Customer ?? throw new MaxioApiException(HttpStatusCode.BadGateway, "Maxio did not return the created customer.");
    }

    public async Task<IReadOnlyList<MaxioSubscription>> GetCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken)
    {
        var result = await SendAsync<JsonElement>(
            HttpMethod.Get,
            $"customers/{customerId}/subscriptions.json",
            null,
            false,
            cancellationToken);

        var subscriptions = new List<MaxioSubscription>();
        foreach (var item in ReadCollectionItems(result))
        {
            var subscriptionElement = item.TryGetProperty("subscription", out var wrappedSubscription) ? wrappedSubscription : item;
            if (subscriptionElement.ValueKind == JsonValueKind.Object)
            {
                var subscription = subscriptionElement.Deserialize<MaxioSubscription>(JsonOptions);
                if (subscription is not null)
                {
                    subscriptions.Add(subscription);
                }
            }
        }

        return subscriptions;
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(
        int customerId,
        string planHandle,
        string subscriptionReference,
        CancellationToken cancellationToken)
    {
        var site = await GetSiteAsync(cancellationToken);
        var paymentCollectionMethod = site.RelationshipInvoicingEnabled switch
        {
            true => "remittance",
            false => "invoice",
            null => throw new MaxioApiException(HttpStatusCode.BadGateway, "Maxio did not return the site's invoice architecture.")
        };

        var payload = new
        {
            subscription = new
            {
                product_handle = planHandle,
                customer_id = customerId,
                reference = subscriptionReference,
                payment_collection_method = paymentCollectionMethod
            },
            uniqueness_token = subscriptionReference
        };

        var result = await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Post, "subscriptions.json", payload, false, cancellationToken);
        return result?.Subscription ?? throw new MaxioApiException(HttpStatusCode.BadGateway, "Maxio did not return the created subscription.");
    }

    private async Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken)
    {
        var result = await SendAsync<MaxioSiteResponse>(HttpMethod.Get, "site.json", null, false, cancellationToken);
        return result?.Site ?? throw new MaxioApiException(HttpStatusCode.BadGateway, "Maxio did not return site details.");
    }

    public static string CreateDeterministicToken(string value)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return new Guid(hash.AsSpan(0, 16)).ToString("D");
    }

    private async Task<T?> SendAsync<T>(
        HttpMethod method,
        string relativePath,
        object? payload,
        bool allowNotFound,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, BuildUri(relativePath));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ApiKey}:X"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);

        if (payload is not null)
        {
            request.Content = JsonContent.Create(payload, options: JsonOptions);
        }

        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
        {
            return default;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new MaxioApiException(response.StatusCode, "Maxio returned an unsuccessful response.");
        }

        try
        {
            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken);
        }
        catch (JsonException)
        {
            throw new MaxioApiException(HttpStatusCode.BadGateway, "Maxio returned an unreadable response.");
        }
    }

    private Uri BuildUri(string relativePath)
    {
        var baseAddress = _httpClient.BaseAddress!.AbsoluteUri.TrimEnd('/');
        return new Uri($"{baseAddress}/{relativePath}", UriKind.Absolute);
    }

    private static List<JsonElement> ReadCollectionItems(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Array)
        {
            return root.EnumerateArray().ToList();
        }

        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("items", out var items) &&
            items.ValueKind == JsonValueKind.Array)
        {
            return items.EnumerateArray().ToList();
        }

        return new List<JsonElement>();
    }
}

public sealed class MaxioApiException : Exception
{
    public MaxioApiException(HttpStatusCode statusCode, string message) : base(message)
    {
        StatusCode = statusCode;
    }

    public HttpStatusCode StatusCode { get; }
}

public sealed class MaxioProduct
{
    public string? Handle { get; set; }
    public string? Name { get; set; }
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public int Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public string? ArchivedAt { get; set; }
    public bool? RequireCreditCard { get; set; }
}

public sealed class MaxioSiteResponse
{
    public MaxioSite? Site { get; set; }
}

public sealed class MaxioSite
{
    public string? Currency { get; set; }
    public bool? RelationshipInvoicingEnabled { get; set; }
}

public sealed class MaxioCustomerResponse
{
    public MaxioCustomer? Customer { get; set; }
}

public sealed class MaxioCustomer
{
    public int Id { get; set; }
    public string? Reference { get; set; }
}

public sealed class MaxioSubscriptionResponse
{
    public MaxioSubscription? Subscription { get; set; }
}

public sealed class MaxioSubscription
{
    public int Id { get; set; }
    public string? Reference { get; set; }
    public string? State { get; set; }
    public long ProductPriceInCents { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? NextAssessmentAt { get; set; }
    public MaxioSubscriptionProduct? Product { get; set; }
}

public sealed class MaxioSubscriptionProduct
{
    public string? Handle { get; set; }
    public string? Name { get; set; }
    public MaxioSubscriptionProductFamily? ProductFamily { get; set; }
}

public sealed class MaxioSubscriptionProductFamily
{
    public string? Handle { get; set; }
}

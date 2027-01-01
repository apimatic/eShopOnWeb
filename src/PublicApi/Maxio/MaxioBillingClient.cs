using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed class MaxioBillingClient
{
    private const int PageSize = 200;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly MaxioOptions _options;

    public MaxioBillingClient(HttpClient httpClient, IOptions<MaxioOptions> options)
    {
        _httpClient = httpClient;
        _options = options.Value;
    }

    public async Task<IReadOnlyList<MaxioProduct>> GetFamilyProductsAsync(CancellationToken cancellationToken)
    {
        var products = new List<MaxioProduct>();
        var familySegment = "handle:" + Uri.EscapeDataString(_options.ProductFamilyHandle);

        for (var page = 1; page <= 50; page++)
        {
            var response = await SendAsync<List<ProductListItem>>(
                HttpMethod.Get,
                $"/product_families/{familySegment}/products.json?page={page}&per_page={PageSize}",
                null,
                allowNotFound: false,
                cancellationToken) ?? throw new InvalidOperationException("Maxio returned an empty product list response.");

            var pageProducts = response
                .Where(item => item.Product is not null)
                .Select(item => item.Product!)
                .ToList();

            products.AddRange(pageProducts);
            if (pageProducts.Count < PageSize)
            {
                return products;
            }
        }

        throw new InvalidOperationException("The Maxio product family returned more pages than the supported safety limit.");
    }

    public async Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken)
    {
        var response = await SendAsync<SiteResponse>(HttpMethod.Get, "/site.json", null, false, cancellationToken)
            ?? throw new InvalidOperationException("Maxio returned an empty site response.");
        return response.Site ?? throw new InvalidOperationException("Maxio did not return the site record.");
    }

    public Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var query = Uri.EscapeDataString(reference);
        return ReadNotFoundAsNullAsync<CustomerResponse, MaxioCustomer>(
            $"/customers/lookup.json?reference={query}",
            cancellationToken,
            response => response.Customer);
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(
        string reference,
        string firstName,
        string lastName,
        string email,
        CancellationToken cancellationToken)
    {
        var request = new CustomerCreateRequest
        {
            Customer = new CustomerCreateAttributes
            {
                Reference = reference,
                FirstName = firstName,
                LastName = lastName,
                Email = email
            }
        };

        var response = await SendAsync<CustomerResponse>(
            HttpMethod.Post,
            "/customers.json",
            request,
            false,
            cancellationToken) ?? throw new InvalidOperationException("Maxio returned an empty customer response.");

        return response.Customer ?? throw new InvalidOperationException("Maxio created a customer without returning the customer record.");
    }

    public Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var query = Uri.EscapeDataString(reference);
        return ReadNotFoundAsNullAsync<SubscriptionResponse, MaxioSubscription>(
            $"/subscriptions/lookup.json?reference={query}",
            cancellationToken,
            response => response.Subscription);
    }

    public Task<MaxioSubscription?> GetSubscriptionAsync(int subscriptionId, CancellationToken cancellationToken)
    {
        return ReadNotFoundAsNullAsync<SubscriptionResponse, MaxioSubscription>(
            $"/subscriptions/{subscriptionId}.json",
            cancellationToken,
            response => response.Subscription);
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(
        string planHandle,
        int customerId,
        string subscriptionReference,
        string paymentCollectionMethod,
        CancellationToken cancellationToken)
    {
        var request = new SubscriptionCreateRequest
        {
            Subscription = new SubscriptionCreateAttributes
            {
                ProductHandle = planHandle,
                CustomerId = customerId,
                Reference = subscriptionReference,
                PaymentCollectionMethod = paymentCollectionMethod
            }
        };

        var response = await SendAsync<SubscriptionResponse>(
            HttpMethod.Post,
            "/subscriptions.json",
            request,
            false,
            cancellationToken) ?? throw new InvalidOperationException("Maxio returned an empty subscription response.");

        return response.Subscription ?? throw new InvalidOperationException("Maxio created a subscription without returning the subscription record.");
    }

    private async Task<TItem?> ReadNotFoundAsNullAsync<TResponse, TItem>(
        string path,
        CancellationToken cancellationToken,
        Func<TResponse, TItem?> selector)
        where TResponse : class
        where TItem : class
    {
        var response = await SendAsync<TResponse>(HttpMethod.Get, path, null, true, cancellationToken);
        return response is null ? null : selector(response);
    }

    private async Task<TResponse?> SendAsync<TResponse>(
        HttpMethod method,
        string path,
        object? body,
        bool allowNotFound,
        CancellationToken cancellationToken)
        where TResponse : class
    {
        var apiBase = new Uri(_httpClient.BaseAddress!.AbsoluteUri.TrimEnd('/') + "/", UriKind.Absolute);
        var requestPath = path.TrimStart('/');
        using var request = new HttpRequestMessage(method, new Uri(apiBase, requestPath));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: JsonOptions);
        }

        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new MaxioApiException(response.StatusCode);
        }

        return await response.Content.ReadFromJsonAsync<TResponse>(JsonOptions, cancellationToken)
            ?? throw new InvalidOperationException("Maxio returned an empty JSON response.");
    }

    private sealed class ProductListItem
    {
        [JsonPropertyName("product")]
        public MaxioProduct? Product { get; set; }
    }

    private sealed class CustomerCreateRequest
    {
        [JsonPropertyName("customer")]
        public CustomerCreateAttributes Customer { get; set; } = new();
    }

    private sealed class CustomerCreateAttributes
    {
        [JsonPropertyName("reference")]
        public string Reference { get; set; } = string.Empty;

        [JsonPropertyName("first_name")]
        public string FirstName { get; set; } = string.Empty;

        [JsonPropertyName("last_name")]
        public string LastName { get; set; } = string.Empty;

        [JsonPropertyName("email")]
        public string Email { get; set; } = string.Empty;
    }

    private sealed class SubscriptionCreateRequest
    {
        [JsonPropertyName("subscription")]
        public SubscriptionCreateAttributes Subscription { get; set; } = new();
    }

    private sealed class SubscriptionCreateAttributes
    {
        [JsonPropertyName("product_handle")]
        public string ProductHandle { get; set; } = string.Empty;

        [JsonPropertyName("customer_id")]
        public int CustomerId { get; set; }

        [JsonPropertyName("reference")]
        public string Reference { get; set; } = string.Empty;

        [JsonPropertyName("payment_collection_method")]
        public string PaymentCollectionMethod { get; set; } = string.Empty;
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
    public int Id { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("handle")]
    public string? Handle { get; set; }

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("price_in_cents")]
    public long? PriceInCents { get; set; }

    [JsonPropertyName("interval")]
    public int? Interval { get; set; }

    [JsonPropertyName("interval_unit")]
    public string? IntervalUnit { get; set; }

    [JsonPropertyName("require_credit_card")]
    public bool RequireCreditCard { get; set; }

    [JsonPropertyName("archived_at")]
    public DateTimeOffset? ArchivedAt { get; set; }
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

    [JsonPropertyName("reference")]
    public string? Reference { get; set; }

    [JsonPropertyName("state")]
    public string? State { get; set; }

    [JsonPropertyName("product_price_in_cents")]
    public long? ProductPriceInCents { get; set; }

    [JsonPropertyName("next_assessment_at")]
    public DateTimeOffset? NextAssessmentAt { get; set; }

    [JsonPropertyName("current_period_ends_at")]
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }

    [JsonPropertyName("customer")]
    public MaxioCustomer? Customer { get; set; }

    [JsonPropertyName("product")]
    public MaxioProduct? Product { get; set; }
}

public sealed class MaxioSite
{
    [JsonPropertyName("currency")]
    public string? Currency { get; set; }

    [JsonPropertyName("relationship_invoicing_enabled")]
    public bool RelationshipInvoicingEnabled { get; set; }
}

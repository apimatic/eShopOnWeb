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
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class MaxioBillingClient : IMaxioBillingClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _httpClient;
    private readonly MaxioOptions _options;
    private readonly IHostEnvironment _environment;

    public MaxioBillingClient(HttpClient httpClient, IOptions<MaxioOptions> options, IHostEnvironment environment)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _environment = environment;

        var baseAddress = string.IsNullOrWhiteSpace(_options.BaseUrl)
            ? $"https://{_options.Subdomain}.chargify.com/"
            : _options.BaseUrl.TrimEnd('/') + "/";
        _httpClient.BaseAddress = new Uri(baseAddress, UriKind.Absolute);
        _httpClient.Timeout = TimeSpan.FromSeconds(30);
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_options.ApiKey}:X"));
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
    }

    public async Task<MaxioCatalog> GetCatalogAsync(CancellationToken cancellationToken)
    {
        var siteTask = GetAsync<MaxioSiteResponse>("site.json", cancellationToken);
        var productsTask = GetAllProductsAsync(cancellationToken);
        await Task.WhenAll(siteTask, productsTask);

        var site = siteTask.Result.Site;
        if (_environment.IsDevelopment() && !site.Test)
        {
            throw new InvalidOperationException("The configured Maxio site is not a test site. Development requires a Maxio sandbox site.");
        }

        var plans = productsTask.Result
            .Select(item => item.Product)
            .Where(product => product is not null && product.ArchivedAt is null && !product.RequiresPaymentMethod)
            .Where(product => !string.IsNullOrWhiteSpace(product!.Handle))
            .Select(product => new MaxioPlan(
                product!.Handle!,
                product.Name,
                product.PriceInCents,
                product.Interval,
                product.IntervalUnit,
                product.RequiresPaymentMethod))
            .ToArray();

        var paymentCollectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice";
        return new MaxioCatalog(site.Currency, paymentCollectionMethod, plans);
    }

    private async Task<List<MaxioProductEnvelope>> GetAllProductsAsync(CancellationToken cancellationToken)
    {
        const int pageSize = 200;
        var products = new List<MaxioProductEnvelope>();
        for (var page = 1; ; page++)
        {
            var path = $"product_families/handle:{Uri.EscapeDataString(_options.ProductFamilyHandle)}/products.json?page={page}&per_page={pageSize}";
            var pageProducts = await GetAsync<List<MaxioProductEnvelope>>(path, cancellationToken);
            products.AddRange(pageProducts);
            if (pageProducts.Count < pageSize)
            {
                return products;
            }
        }
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        using var response = await _httpClient.GetAsync(path, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        EnsureSuccess(response);
        var result = await response.Content.ReadFromJsonAsync<MaxioCustomerResponse>(JsonOptions, cancellationToken);
        return result?.Customer ?? throw new InvalidOperationException("Maxio returned an empty customer response.");
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerCreate customer, CancellationToken cancellationToken)
    {
        using var response = await _httpClient.PostAsJsonAsync("customers.json", new
        {
            customer = new
            {
                first_name = customer.FirstName,
                last_name = customer.LastName,
                email = customer.Email,
                reference = customer.Reference
            }
        }, JsonOptions, cancellationToken);
        EnsureSuccess(response);
        var result = await response.Content.ReadFromJsonAsync<MaxioCustomerResponse>(JsonOptions, cancellationToken);
        return result?.Customer ?? throw new InvalidOperationException("Maxio returned an empty customer response.");
    }

    public async Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";
        using var response = await _httpClient.GetAsync(path, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        EnsureSuccess(response);
        var result = await response.Content.ReadFromJsonAsync<MaxioSubscriptionResponse>(JsonOptions, cancellationToken);
        return result?.Subscription ?? throw new InvalidOperationException("Maxio returned an empty subscription response.");
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(
        string productHandle,
        int customerId,
        string reference,
        string paymentCollectionMethod,
        CancellationToken cancellationToken)
    {
        using var response = await _httpClient.PostAsJsonAsync("subscriptions.json", new
        {
            subscription = new
            {
                product_handle = productHandle,
                customer_id = customerId,
                reference,
                payment_collection_method = paymentCollectionMethod
            }
        }, JsonOptions, cancellationToken);
        EnsureSuccess(response);
        var result = await response.Content.ReadFromJsonAsync<MaxioSubscriptionResponse>(JsonOptions, cancellationToken);
        return result?.Subscription ?? throw new InvalidOperationException("Maxio returned an empty subscription response.");
    }

    private async Task<T> GetAsync<T>(string path, CancellationToken cancellationToken)
    {
        using var response = await _httpClient.GetAsync(path, cancellationToken);
        EnsureSuccess(response);
        return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken)
            ?? throw new InvalidOperationException("Maxio returned an empty response.");
    }

    private static void EnsureSuccess(HttpResponseMessage response)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw new MaxioApiException(response.StatusCode);
        }
    }

    private sealed class MaxioSiteResponse
    {
        [JsonPropertyName("site")]
        public MaxioSite Site { get; init; } = new();
    }

    private sealed class MaxioSite
    {
        [JsonPropertyName("currency")]
        public string Currency { get; init; } = string.Empty;

        [JsonPropertyName("test")]
        public bool Test { get; init; }

        [JsonPropertyName("relationship_invoicing_enabled")]
        public bool RelationshipInvoicingEnabled { get; init; }
    }

    private sealed class MaxioProductEnvelope
    {
        [JsonPropertyName("product")]
        public MaxioProduct? Product { get; init; }
    }

    private sealed class MaxioProduct
    {
        [JsonPropertyName("handle")]
        public string? Handle { get; init; }

        [JsonPropertyName("name")]
        public string Name { get; init; } = string.Empty;

        [JsonPropertyName("price_in_cents")]
        public long PriceInCents { get; init; }

        [JsonPropertyName("interval")]
        public int Interval { get; init; }

        [JsonPropertyName("interval_unit")]
        public string IntervalUnit { get; init; } = string.Empty;

        [JsonPropertyName("require_credit_card")]
        public bool RequiresPaymentMethod { get; init; }

        [JsonPropertyName("archived_at")]
        public DateTimeOffset? ArchivedAt { get; init; }
    }

    private sealed class MaxioCustomerResponse
    {
        [JsonPropertyName("customer")]
        public MaxioCustomer? Customer { get; init; }
    }

    private sealed class MaxioSubscriptionResponse
    {
        [JsonPropertyName("subscription")]
        public MaxioSubscription? Subscription { get; init; }
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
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

namespace Microsoft.eShopWeb.PublicApi.Maxio;

// Operation paths, envelopes, statuses and Basic auth come from maxio-spec/maxio/openapi.yaml.
internal sealed class MaxioClient(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
{
    private const int PageSize = 200;
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public async Task<MaxioSite> ReadSiteAsync(CancellationToken ct) =>
        Required((await SendAsync<SiteResponse>("readSite", HttpMethod.Get, "site.json", HttpStatusCode.OK, ct))?.Site);

    public async Task<ProductFamilyResponse[]> ListFamiliesAsync(CancellationToken ct) =>
        Required(await SendAsync<ProductFamilyResponse[]>("listProductFamilies", HttpMethod.Get,
            "product_families.json", HttpStatusCode.OK, ct));

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(long familyId, CancellationToken ct)
    {
        var products = new List<MaxioProduct>();
        for (var page = 1; ; page++)
        {
            var path = FormattableString.Invariant($"product_families/{familyId}/products.json?page={page}&per_page={PageSize}");
            var response = Required(await SendAsync<ProductResponse[]>("listProductsForProductFamily", HttpMethod.Get,
                path, HttpStatusCode.OK, ct));
            foreach (var item in response)
                products.Add(Required(item?.Product));
            if (response.Length < PageSize)
                return products;
        }
    }

    public async Task<MaxioProduct?> ReadProductAsync(string handle, CancellationToken ct) =>
        (await SendAsync<ProductResponse>("readProductByHandle", HttpMethod.Get,
            $"products/handle/{Uri.EscapeDataString(handle)}.json", HttpStatusCode.OK, ct, allowNotFound: true))?.Product;

    public async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        // listCustomers expressly supports searching by reference. Only accept an exact match;
        // the search may return partial matches and the dedicated lookup doesn't specify a miss status.
        for (var page = 1; ; page++)
        {
            var path = FormattableString.Invariant($"customers.json?q={Uri.EscapeDataString(reference)}&page={page}&per_page={PageSize}");
            var response = Required(await SendAsync<CustomerResponse[]>("listCustomers", HttpMethod.Get,
                path, HttpStatusCode.OK, ct));
            foreach (var item in response)
            {
                var customer = Required(item?.Customer);
                if (customer.Reference == reference)
                    return customer;
            }
            if (response.Length < PageSize)
                return null;
        }
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(CreateCustomer customer, CancellationToken ct) =>
        Required((await SendAsync<CustomerResponse>("createCustomer", HttpMethod.Post, "customers.json",
            HttpStatusCode.OK, ct, new CreateCustomerRequest(customer)))?.Customer);

    public async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken ct) =>
        (await SendAsync<SubscriptionResponse>("findSubscription", HttpMethod.Get,
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", HttpStatusCode.OK, ct,
            allowNotFound: true))?.Subscription;

    public async Task<MaxioSubscription> CreateSubscriptionAsync(CreateSubscription subscription, CancellationToken ct) =>
        Required((await SendAsync<SubscriptionResponse>("createSubscription", HttpMethod.Post, "subscriptions.json",
            HttpStatusCode.Created, ct, new CreateSubscriptionRequest(subscription)))?.Subscription);

    public async Task<SubscriptionResponse[]> ListSubscriptionsAsync(long customerId, CancellationToken ct) =>
        Required(await SendAsync<SubscriptionResponse[]>("listCustomerSubscriptions", HttpMethod.Get,
            $"customers/{customerId.ToString(CultureInfo.InvariantCulture)}/subscriptions.json", HttpStatusCode.OK, ct));

    private async Task<T?> SendAsync<T>(string operation, HttpMethod method, string path, HttpStatusCode expected,
        CancellationToken ct, object? body = null, bool allowNotFound = false) where T : class
    {
        var apiKey = options.Value.ApiKey;
        if (http.BaseAddress is null || string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(options.Value.ProductFamilyHandle))
            throw new MaxioException(MaxioFailure.NotConfigured);

        // Treat the override's path as a prefix, regardless of whether it ends in a slash.
        var address = new Uri(http.BaseAddress.AbsoluteUri.TrimEnd('/') + "/" + path);
        using var request = new HttpRequestMessage(method, address);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes(apiKey + ":x")));
        if (body is not null)
            request.Content = JsonContent.Create(body, options: Json);

        try
        {
            using var response = await http.SendAsync(request, ct);
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
                return null;
            if (response.StatusCode == expected)
                return Required(await response.Content.ReadFromJsonAsync<T>(Json, ct));

            // In particular, createCustomer uses Error-Array-Map-Response and createSubscription
            // uses Error-List-Response for 422. Never forward raw provider errors/PII to the caller.
            logger.LogWarning("Maxio {Operation} returned HTTP {StatusCode}", operation, (int)response.StatusCode);
            throw new MaxioException(response.StatusCode == HttpStatusCode.UnprocessableEntity && method == HttpMethod.Post
                ? MaxioFailure.Rejected : MaxioFailure.Provider);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Maxio {Operation} timed out", operation);
            throw new MaxioException(MaxioFailure.Timeout);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or NotSupportedException)
        {
            logger.LogWarning("Maxio {Operation} failed ({FailureType})", operation, ex.GetType().Name);
            throw new MaxioException(MaxioFailure.Provider);
        }
    }

    private static T Required<T>(T? value) where T : class => value ?? throw new MaxioException(MaxioFailure.Provider);
}

internal enum MaxioFailure { NotConfigured, Provider, Timeout, Rejected }

internal sealed class MaxioException(MaxioFailure failure) : Exception("Maxio billing operation failed.")
{
    public MaxioFailure Failure { get; } = failure;
}

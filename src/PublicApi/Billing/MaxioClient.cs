using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

// The wire projections below are subsets of maxio-spec/maxio/components/schemas.
// Use the operation IDs in openapi.yaml to locate the corresponding request/response contracts.
internal sealed class MaxioClient(HttpClient http, IOptions<MaxioOptions> options)
{
    public const string HttpClientName = "Maxio";
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly MaxioOptions _options = options.Value;

    internal string ProductFamilyHandle => _options.ProductFamilyHandle ?? throw new MaxioException(unavailable: true);

    public async Task<Site> ReadSiteAsync(CancellationToken ct) =>
        (await SendAsync<SiteEnvelope>("site.json", ct)).Site ?? throw new MaxioException();

    public async Task<ProductEnvelope[]> ListProductsAsync(int page, int perPage, CancellationToken ct) =>
        await SendAsync<ProductEnvelope[]>(FormattableString.Invariant(
            $"product_families/handle:{Uri.EscapeDataString(ProductFamilyHandle)}/products.json?page={page}&per_page={perPage}"), ct);

    public async Task<Product?> ReadProductAsync(string handle, CancellationToken ct) =>
        (await LookupAsync<ProductEnvelope>($"products/handle/{Uri.EscapeDataString(handle)}.json", ct))?.Product;

    public async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct) =>
        (await LookupAsync<CustomerEnvelope>($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", ct))?.Customer;

    public async Task<Customer> CreateCustomerAsync(string reference, string email, string firstName, string lastName, CancellationToken ct) =>
        (await SendAsync<CustomerEnvelope>("customers.json", ct, new
        {
            customer = new { firstName, lastName, email, reference }
        })).Customer ?? throw new MaxioException();

    public async Task<Subscription?> FindSubscriptionAsync(string reference, CancellationToken ct) =>
        (await LookupAsync<SubscriptionEnvelope>($"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", ct))?.Subscription;

    public async Task<Subscription> CreateSubscriptionAsync(long customerId, string productHandle, string reference,
        string paymentCollectionMethod, CancellationToken ct) =>
        (await SendAsync<SubscriptionEnvelope>("subscriptions.json", ct, new
        {
            subscription = new { customerId, productHandle, reference, paymentCollectionMethod }
        })).Subscription ?? throw new MaxioException();

    public Task<SubscriptionEnvelope[]> ListCustomerSubscriptionsAsync(long customerId, CancellationToken ct) =>
        SendAsync<SubscriptionEnvelope[]>(FormattableString.Invariant($"customers/{customerId}/subscriptions.json"), ct);

    private async Task<T?> LookupAsync<T>(string path, CancellationToken ct) where T : class
    {
        try
        {
            return await SendAsync<T>(path, ct);
        }
        catch (MaxioException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<T> SendAsync<T>(string path, CancellationToken ct, object? body = null) where T : class
    {
        if (http.BaseAddress is null || string.IsNullOrWhiteSpace(_options.ApiKey) ||
            string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
            throw new MaxioException(unavailable: true);

        // Append to the configured base, preserving any override path prefix with or without a trailing slash.
        var baseUrl = http.BaseAddress.AbsoluteUri;
        var url = new Uri((baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/") + path);
        using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ApiKey}:x")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
            request.Content = JsonContent.Create(body, options: Json);

        try
        {
            using var response = await http.SendAsync(request, ct);
            // Never expose Maxio's Error-List-Response to a shopper: it can include input/PII.
            if (!response.IsSuccessStatusCode)
                throw new MaxioException(response.StatusCode);
            return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw new MaxioException();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new MaxioException(unavailable: true);
        }
        catch (HttpRequestException)
        {
            throw new MaxioException(unavailable: true);
        }
        catch (JsonException)
        {
            throw new MaxioException();
        }
    }

    internal sealed record SiteEnvelope(Site? Site);
    internal sealed record Site(long Id, string? Currency, bool RelationshipInvoicingEnabled);
    internal sealed record ProductEnvelope(Product? Product);
    internal sealed record Product(string? Handle, string? Name, string? Description, long? PriceInCents,
        int? Interval, string? IntervalUnit, DateTimeOffset? ArchivedAt, ProductFamily? ProductFamily,
        bool RequireCreditCard, bool RequireBillingAddress, bool RequireShippingAddress);
    internal sealed record ProductFamily(string? Handle);
    internal sealed record CustomerEnvelope(Customer? Customer);
    internal sealed record Customer(long Id, string? Reference);
    internal sealed record SubscriptionEnvelope(Subscription? Subscription);
    internal sealed record Subscription(long Id, string? Reference, string? State, long? ProductPriceInCents,
        string? Currency, DateTimeOffset? CurrentPeriodEndsAt, Customer? Customer, Product? Product);
}

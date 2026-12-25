using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class MaxioClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly HttpClient _http;
    private readonly ILogger<MaxioClient> _logger;
    private readonly AuthenticationHeaderValue? _authorization;

    public MaxioClient(HttpClient http, MaxioOptions options, ILogger<MaxioClient> logger)
    {
        _http = http;
        _logger = logger;
        if (http.BaseAddress != null && options.ApiKey != null)
        {
            _authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes(options.ApiKey + ":X")));
        }
    }

    public bool IsConfigured => _authorization != null;

    public Task<SiteEnvelope> ReadSiteAsync(CancellationToken ct) =>
        GetAsync<SiteEnvelope>("site.json", ct);

    public Task<ProductEnvelope[]> ListProductsAsync(int page, int pageSize, CancellationToken ct) =>
        GetAsync<ProductEnvelope[]>(FormattableString.Invariant($"products.json?page={page}&per_page={pageSize}&include_archived=false"), ct);

    public Task<ProductEnvelope?> FindProductAsync(string handle, CancellationToken ct) =>
        FindAsync<ProductEnvelope>($"products/handle/{Uri.EscapeDataString(handle)}.json", ct);

    public Task<CustomerEnvelope?> FindCustomerAsync(string reference, CancellationToken ct) =>
        FindAsync<CustomerEnvelope>($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", ct);

    public Task<CustomerEnvelope> CreateCustomerAsync(string email, string reference, CancellationToken ct) =>
        SendAsync<CustomerEnvelope>(HttpMethod.Post, "customers.json",
            new { Customer = new { FirstName = "eShop", LastName = "Shopper", Email = email, Reference = reference } }, ct);

    public Task<SubscriptionEnvelope?> FindSubscriptionAsync(string reference, CancellationToken ct) =>
        FindAsync<SubscriptionEnvelope>($"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", ct);

    public Task<SubscriptionEnvelope> CreateSubscriptionAsync(long customerId, string productHandle, string reference,
        string collectionMethod, CancellationToken ct) =>
        SendAsync<SubscriptionEnvelope>(HttpMethod.Post, "subscriptions.json",
            new { Subscription = new { CustomerId = customerId, ProductHandle = productHandle, Reference = reference, PaymentCollectionMethod = collectionMethod } }, ct);

    public Task<SubscriptionEnvelope[]> ListSubscriptionsAsync(long customerId, CancellationToken ct) =>
        GetAsync<SubscriptionEnvelope[]>(FormattableString.Invariant($"customers/{customerId}/subscriptions.json"), ct);

    private Task<T> GetAsync<T>(string route, CancellationToken ct) => SendAsync<T>(HttpMethod.Get, route, null, ct);

    private async Task<T?> FindAsync<T>(string route, CancellationToken ct) where T : class
    {
        try { return await GetAsync<T>(route, ct); }
        catch (MaxioException ex) when (ex.Status == HttpStatusCode.NotFound) { return null; }
    }

    private async Task<T> SendAsync<T>(HttpMethod method, string route, object? body, CancellationToken ct)
    {
        if (!IsConfigured)
            throw new BillingException(HttpStatusCode.ServiceUnavailable, "Subscription billing is not configured.");

        // Preserve any path prefix in the configured API base address, with or without a trailing slash.
        var baseAddress = _http.BaseAddress!.AbsoluteUri;
        using var request = new HttpRequestMessage(method, baseAddress + (baseAddress.EndsWith('/') ? "" : "/") + route);
        request.Headers.Authorization = _authorization;
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body != null)
            request.Content = JsonContent.Create(body, options: Json);

        try
        {
            using var response = await _http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                // Never read/log/return Maxio's error body: it can contain billing details or customer data.
                if (response.StatusCode != HttpStatusCode.NotFound)
                    _logger.LogWarning("Maxio {Method} returned HTTP {StatusCode}.", method, (int)response.StatusCode);
                throw new MaxioException(response.StatusCode);
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, ct)
                ?? throw new MaxioException(null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("Maxio {Method} timed out.", method);
            throw new MaxioException(HttpStatusCode.GatewayTimeout);
        }
        catch (HttpRequestException)
        {
            _logger.LogWarning("Maxio {Method} failed at the transport layer.", method);
            throw new MaxioException(null);
        }
        catch (JsonException)
        {
            _logger.LogWarning("Maxio {Method} returned invalid JSON.", method);
            throw new MaxioException(null);
        }
    }
}

internal sealed class MaxioException(HttpStatusCode? status) : Exception("Maxio request failed.")
{
    public HttpStatusCode? Status { get; } = status;
    public bool MayHaveCreated => Status is null or HttpStatusCode.UnprocessableEntity or HttpStatusCode.RequestTimeout
        || (int)Status.Value >= 500;
}

internal sealed record SiteEnvelope(MaxioSite Site);
internal sealed record MaxioSite(string? Currency, bool? Test, bool? RelationshipInvoicingEnabled);
internal sealed record ProductEnvelope(MaxioProduct Product);
internal sealed record MaxioProduct(long Id, string? Handle, string? Name, string? Description, long? PriceInCents,
    int? Interval, string? IntervalUnit, DateTimeOffset? ArchivedAt, bool? RequireCreditCard, MaxioProductFamily? ProductFamily);
internal sealed record MaxioProductFamily(string? Handle);
internal sealed record CustomerEnvelope(MaxioCustomer Customer);
internal sealed record MaxioCustomer(long Id, string? Reference);
internal sealed record SubscriptionEnvelope(MaxioSubscription Subscription);
internal sealed record MaxioSubscription(long Id, string? Reference, string? State, long? ProductPriceInCents,
    DateTimeOffset? NextAssessmentAt, string? Currency, MaxioProduct? Product, MaxioCustomer? Customer);

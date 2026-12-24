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
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioClient
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly HttpClient _http;
    private readonly string _family;

    private readonly ILogger<MaxioClient> _logger;

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        _logger = logger;
        var settings = options.Value;
        _http = http;
        _http.BaseAddress = settings.GetBaseAddress();
        _family = settings.ProductFamilyHandle!;
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{settings.ApiKey}:x")));
    }

    internal string Site => _http.BaseAddress!.AbsoluteUri.TrimEnd('/');

    internal async Task<(SubscriptionCatalog Catalog, string CollectionMethod)> GetCatalogAsync(CancellationToken ct)
    {
        var site = (await GetAsync<SiteResponse>("site.json", ct)).Site;
        if (site?.RelationshipInvoicingEnabled == null || string.IsNullOrWhiteSpace(site.Currency))
            throw new BillingException(BillingError.InvalidResponse);

        // Cardless signup uses invoice collection. Collection-Method.yaml defines
        // a different value for relationship invoicing vs legacy statements.
        var method = site.RelationshipInvoicingEnabled.Value ? "remittance" : "invoice";
        const int pageSize = 200;
        var plans = new List<SubscriptionPlan>();
        var path = $"product_families/handle:{Uri.EscapeDataString(_family)}/products.json";
        for (var page = 1; ; page++)
        {
            var items = await GetAsync<ProductResponse[]>($"{path}?page={page}&per_page={pageSize}&include_archived=false", ct);
            foreach (var item in items)
            {
                var product = item?.Product ?? throw new BillingException(BillingError.InvalidResponse);
                if (product.ArchivedAt == null && product.ProductFamily?.ArchivedAt == null &&
                    (product.ProductFamily?.Handle == null || product.ProductFamily.Handle == _family) &&
                    !string.IsNullOrWhiteSpace(product.Handle) && !product.RequireCreditCard &&
                    !product.RequireBillingAddress && !product.RequireShippingAddress)
                    plans.Add(product.ToPlan());
            }
            if (items.Length < pageSize) return (new SubscriptionCatalog(site.Currency, plans), method);
        }
    }

    internal async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var result = await SendAsync<CustomerResponse>(path, null, ct, allowMissing: true);
        return result == null ? null : VerifyCustomer(result, reference);
    }

    internal async Task<Customer> CreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        // Identity has no personal name fields. Use an account label, not an inferred legal name.
        var payload = new { customer = new { first_name = "eShop", last_name = "Shopper", email, reference } };
        var result = await SendAsync<CustomerResponse>("customers.json", payload, ct);
        return VerifyCustomer(result!, reference);
    }

    private static Customer VerifyCustomer(CustomerResponse result, string reference)
    {
        if (result.Customer is not { Id: > 0 } customer || customer.Reference != reference)
            throw new BillingException(BillingError.InvalidResponse);
        return customer;
    }

    internal async Task<IReadOnlyList<ShopperSubscription>> ListSubscriptionsAsync(Customer customer, CancellationToken ct)
    {
        // This customer-scoped operation returns the complete array (no page parameters).
        var items = await GetAsync<SubscriptionResponse[]>($"customers/{customer.Id}/subscriptions.json", ct);
        var subscriptions = new List<ShopperSubscription>();
        foreach (var item in items)
        {
            var subscription = item?.Subscription ?? throw new BillingException(BillingError.InvalidResponse);
            // Catalog-independent subscriptions can have no product at all.
            if (subscription.Product?.Handle == null || subscription.Product.ProductFamily?.Handle is string family && family != _family)
                continue;
            subscriptions.Add(VerifySubscription(subscription, customer));
        }
        return subscriptions;
    }

    internal async Task<ShopperSubscription> CreateSubscriptionAsync(Customer customer, string handle,
        string reference, string collectionMethod, CancellationToken ct)
    {
        var payload = new
        {
            subscription = new { customer_id = customer.Id, product_handle = handle, reference, payment_collection_method = collectionMethod }
        };
        var result = await SendAsync<SubscriptionResponse>("subscriptions.json", payload, ct);
        if (result?.Subscription?.Product?.Handle != handle)
            throw new BillingException(BillingError.InvalidResponse);
        return VerifySubscription(result.Subscription, customer);
    }

    private static ShopperSubscription VerifySubscription(Subscription subscription, Customer customer)
    {
        if (subscription.Customer != null && (subscription.Customer.Id != customer.Id ||
            subscription.Customer.Reference != null && subscription.Customer.Reference != customer.Reference))
            throw new BillingException(BillingError.InvalidResponse);
        return subscription.ToSubscription();
    }

    private async Task<T> GetAsync<T>(string path, CancellationToken ct) where T : class =>
        await SendAsync<T>(path, null, ct) ?? throw new BillingException(BillingError.InvalidResponse);

    private async Task<T?> SendAsync<T>(string path, object? payload, CancellationToken ct, bool allowMissing = false) where T : class
    {
        // Append to (rather than resolve against) BaseUrl so path prefixes survive without a trailing slash.
        using var request = new HttpRequestMessage(payload == null ? HttpMethod.Get : HttpMethod.Post, $"{Site}/{path}");
        if (payload != null) request.Content = JsonContent.Create(payload, options: Json);
        try
        {
            using var response = await _http.SendAsync(request, ct);
            if (allowMissing && response.StatusCode == HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode)
            {
                // Customer-Error-Response and Error-List-Response may contain PII. Do not forward or log them.
                _logger.LogWarning("Maxio {Method} for {ResponseType} returned HTTP {Status}",
                    request.Method, typeof(T).Name, (int)response.StatusCode);
                var declined = response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or
                    HttpStatusCode.Forbidden or HttpStatusCode.UnprocessableEntity or HttpStatusCode.TooManyRequests;
                throw new BillingException(response.StatusCode switch
                {
                    HttpStatusCode.UnprocessableEntity when payload != null => BillingError.Rejected,
                    HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable => BillingError.Unavailable,
                    HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout => BillingError.Timeout,
                    _ => BillingError.InvalidResponse
                }, requestDeclined: declined);
            }
            return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw new BillingException(BillingError.InvalidResponse);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(BillingError.Timeout);
        }
        catch (HttpRequestException)
        {
            throw new BillingException(BillingError.Unavailable);
        }
        catch (JsonException)
        {
            throw new BillingException(BillingError.InvalidResponse);
        }
    }
}

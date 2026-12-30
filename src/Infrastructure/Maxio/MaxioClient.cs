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

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

internal sealed class MaxioClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly HttpClient _http;
    private readonly MaxioOptions _options;

    public MaxioClient(HttpClient http, MaxioOptions options)
    {
        _http = http;
        _options = options;
    }

    public async Task<Site> GetSiteAsync(CancellationToken ct)
    {
        var response = await GetAsync<SiteResponse>("site.json", ct);
        return response.Site ?? throw new BillingException(BillingError.InvalidResponse);
    }

    public async Task<List<Product>> GetProductsAsync(CancellationToken ct)
    {
        const int pageSize = 200;
        var family = Uri.EscapeDataString(_options.ProductFamilyHandle ?? "");
        var products = new List<Product>();
        for (var page = 1; ; page++)
        {
            var path = $"product_families/handle:{family}/products.json?page={page}&per_page={pageSize}&include_archived=false";
            var items = await GetAsync<ProductResponse[]>(path, ct);
            foreach (var item in items)
            {
                var product = item?.Product ?? throw new BillingException(BillingError.InvalidResponse);
                if (product.ProductFamily?.Handle == _options.ProductFamilyHandle && product.ArchivedAt is null
                    && !product.RequireCreditCard && !string.IsNullOrWhiteSpace(product.Handle))
                {
                    products.Add(product);
                }
            }
            if (items.Length < pageSize)
            {
                return products;
            }
        }
    }

    public async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var response = await SendAsync<CustomerResponse>(path, null, ct, allowMissing: true);
        return response is null ? null : CheckCustomer(response.Customer, reference);
    }

    public async Task<Customer> CreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        // Identity stores no personal names. Use a neutral display name for Maxio's required fields.
        var body = new { customer = new { first_name = "eShop", last_name = "Shopper", email, reference } };
        var response = await SendAsync<CustomerResponse>("customers.json", body, ct);
        return CheckCustomer(response?.Customer, reference);
    }

    private static Customer CheckCustomer(Customer? customer, string reference)
    {
        if (customer is not { Id: > 0 } || customer.Reference != reference)
        {
            throw new BillingException(BillingError.InvalidResponse);
        }
        return customer;
    }

    public async Task<List<Subscription>> GetSubscriptionsAsync(Customer customer, CancellationToken ct)
    {
        var items = await GetAsync<SubscriptionResponse[]>($"customers/{customer.Id}/subscriptions.json", ct);
        var subscriptions = new List<Subscription>();
        foreach (var item in items)
        {
            var subscription = item?.Subscription;
            if (subscription?.Customer != customer)
            {
                throw new BillingException(BillingError.InvalidResponse);
            }
            // Component-only subscriptions have no product.
            if (subscription.Product?.ProductFamily?.Handle == _options.ProductFamilyHandle)
            {
                subscriptions.Add(subscription);
            }
        }
        return subscriptions;
    }

    public async Task<Subscription> CreateSubscriptionAsync(Customer customer, string handle, string reference, CancellationToken ct)
    {
        // No card is collected. Use the invoice collection method for this site's architecture.
        var site = await GetSiteAsync(ct);
        var body = new
        {
            subscription = new
            {
                customer_id = customer.Id,
                product_handle = handle,
                reference,
                payment_collection_method = site.RelationshipInvoicingEnabled ? "remittance" : "invoice"
            }
        };
        var response = await SendAsync<SubscriptionResponse>("subscriptions.json", body, ct);
        var subscription = response?.Subscription;
        if (subscription?.Customer != customer || subscription.Reference != reference
            || subscription.Product?.Handle != handle || subscription.Product.ProductFamily?.Handle != _options.ProductFamilyHandle)
        {
            throw new BillingException(BillingError.InvalidResponse);
        }
        return subscription;
    }

    private async Task<T> GetAsync<T>(string path, CancellationToken ct) where T : class =>
        await SendAsync<T>(path, null, ct) ?? throw new BillingException(BillingError.InvalidResponse);

    private async Task<T?> SendAsync<T>(string path, object? body, CancellationToken ct, bool allowMissing = false)
        where T : class
    {
        if (_http.BaseAddress is null || string.IsNullOrWhiteSpace(_options.ApiKey)
            || string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
        {
            throw new BillingException(BillingError.Unavailable);
        }

        // Keep the full override path, including when the base address has no trailing slash.
        var url = $"{_http.BaseAddress.AbsoluteUri.TrimEnd('/')}/{path}";
        using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ApiKey}:x")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: Json);
        }

        try
        {
            using var response = await _http.SendAsync(request, ct);
            if (allowMissing && response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
            if (body is not null && response.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                // Customer-Error-Response permits both a customer object and a list of messages.
                // Error-List-Response for subscriptions contains only the latter. Never echo PII.
                var error = await response.Content.ReadFromJsonAsync<JsonElement>(Json, ct);
                if (error.ValueKind == JsonValueKind.Object && error.TryGetProperty("errors", out var errors)
                    && (errors.ValueKind == JsonValueKind.Array ||
                        (path == "customers.json" && errors.ValueKind == JsonValueKind.Object)))
                {
                    throw new BillingException(BillingError.Rejected);
                }
                throw new BillingException(BillingError.InvalidResponse);
            }
            if (response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500)
            {
                throw new BillingException(BillingError.Unavailable);
            }
            if (!response.IsSuccessStatusCode)
            {
                throw new BillingException(BillingError.InvalidResponse);
            }
            return await response.Content.ReadFromJsonAsync<T>(Json, ct)
                ?? throw new BillingException(BillingError.InvalidResponse);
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

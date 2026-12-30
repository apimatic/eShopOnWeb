using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioClient
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly HttpClient _http;
    private readonly string _family;

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options)
    {
        _http = http;
        options.Value.ConfigureClient(http);
        _family = options.Value.ProductFamilyHandle;
    }

    internal async Task<Site> ReadSiteAsync(CancellationToken token)
    {
        var response = await GetAsync<SiteResponse>("site.json", token);
        if (string.IsNullOrWhiteSpace(response.Site?.Currency))
        {
            throw new BillingException(BillingFailure.InvalidResponse);
        }

        return response.Site;
    }

    internal async Task<List<Product>> ListProductsAsync(CancellationToken token)
    {
        const int pageSize = 200;
        var path = $"product_families/handle:{Uri.EscapeDataString(_family)}/products.json";
        var products = new List<Product>();
        for (var page = 1; ; page++)
        {
            var items = await GetAsync<ProductResponse[]>($"{path}?page={page}&per_page={pageSize}", token);
            foreach (var item in items)
            {
                var product = item?.Product ?? throw new BillingException(BillingFailure.InvalidResponse);
                if (product.ProductFamily?.Handle == _family && product.ProductFamily.ArchivedAt == null &&
                    product.ArchivedAt == null && !string.IsNullOrWhiteSpace(product.Handle) &&
                    !product.RequireCreditCard && !product.RequireBillingAddress && !product.RequireShippingAddress)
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

    internal async Task<Customer?> FindCustomerAsync(string reference, CancellationToken token)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        using var response = await SendAsync(path, null, token);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        return ReadCustomer(await ReadAsync<CustomerResponse>(response, token), reference);
    }

    internal async Task<Customer> CreateCustomerAsync(string reference, string email, CancellationToken token)
    {
        // Identity stores no personal names. Maxio requires both fields.
        var body = new { customer = new { first_name = "eShop", last_name = "Customer", email, reference } };
        using var response = await SendAsync("customers.json", body, token);
        return ReadCustomer(await ReadAsync<CustomerResponse>(response, token), reference);
    }

    private static Customer ReadCustomer(CustomerResponse response, string reference)
    {
        if (response.Customer?.Reference != reference || response.Customer.Id <= 0)
        {
            throw new BillingException(BillingFailure.InvalidResponse);
        }

        return response.Customer;
    }

    internal async Task<List<MaxioSubscription>> ListSubscriptionsAsync(Customer customer, CancellationToken token)
    {
        var items = await GetAsync<SubscriptionResponse[]>($"customers/{customer.Id}/subscriptions.json", token);
        var subscriptions = new List<MaxioSubscription>();
        foreach (var item in items)
        {
            var subscription = item?.Subscription;
            if (subscription?.Customer?.Id != customer.Id ||
                (subscription.Customer.Reference != null && subscription.Customer.Reference != customer.Reference))
            {
                throw new BillingException(BillingFailure.InvalidResponse);
            }

            // Maxio also supports subscriptions without a product.
            if (subscription.Product?.ProductFamily?.Handle == _family)
            {
                subscriptions.Add(subscription);
            }
        }

        return subscriptions;
    }

    internal async Task<MaxioSubscription> CreateSubscriptionAsync(Customer customer, string handle,
        string reference, Site site, CancellationToken token)
    {
        var body = new
        {
            subscription = new
            {
                product_handle = handle,
                customer_id = customer.Id,
                reference,
                payment_collection_method = site.RelationshipInvoicingEnabled ? "remittance" : "invoice"
            }
        };
        using var response = await SendAsync("subscriptions.json", body, token);
        var subscription = (await ReadAsync<SubscriptionResponse>(response, token)).Subscription;
        if (subscription?.Customer?.Id != customer.Id || subscription.Product?.Handle != handle ||
            subscription.Product.ProductFamily?.Handle != _family || subscription.Reference != reference)
        {
            throw new BillingException(BillingFailure.InvalidResponse);
        }

        return subscription;
    }

    private async Task<T> GetAsync<T>(string path, CancellationToken token) where T : class
    {
        using var response = await SendAsync(path, null, token);
        return await ReadAsync<T>(response, token);
    }

    private async Task<HttpResponseMessage> SendAsync(string path, object? body, CancellationToken token)
    {
        // Preserve a configured base path even when the override has no trailing slash.
        var address = _http.BaseAddress!.OriginalString;
        var url = address.EndsWith('/') ? address + path : $"{address}/{path}";
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, url);
        if (body != null)
        {
            request.Content = JsonContent.Create(body, options: Json);
        }

        try
        {
            return await _http.SendAsync(request, token);
        }
        catch (Exception ex) when (ex is HttpRequestException ||
            (ex is OperationCanceledException && !token.IsCancellationRequested))
        {
            throw new BillingException(BillingFailure.Unavailable);
        }
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken token) where T : class
    {
        if (!response.IsSuccessStatusCode)
        {
            // Customer-Error-Response and Error-List-Response can contain PII. Never relay their content.
            throw new BillingException(response.StatusCode switch
            {
                HttpStatusCode.UnprocessableEntity => BillingFailure.Rejected,
                HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout or >= HttpStatusCode.InternalServerError
                    => BillingFailure.Unavailable,
                _ => BillingFailure.InvalidResponse
            });
        }

        try
        {
            return await response.Content.ReadFromJsonAsync<T>(Json, token)
                ?? throw new BillingException(BillingFailure.InvalidResponse);
        }
        catch (JsonException)
        {
            throw new BillingException(BillingFailure.InvalidResponse);
        }
    }
}

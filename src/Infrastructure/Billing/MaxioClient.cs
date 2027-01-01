using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

internal sealed class MaxioClient
{
    private const int PageSize = 200;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly HttpClient _http;
    private readonly MaxioOptions _options;

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options)
    {
        _http = http;
        _options = options.Value;
        _http.BaseAddress = _options.GetBaseAddress();
    }

    public async Task<Site> ReadSiteAsync(CancellationToken cancellationToken)
    {
        var response = await SendAsync<SiteResponse>(HttpMethod.Get, "site.json", null, cancellationToken);
        return response.Site;
    }

    public async Task<IReadOnlyList<Product>> ListProductsAsync(CancellationToken cancellationToken)
    {
        var family = Uri.EscapeDataString(_options.ProductFamilyHandle ?? "");
        var products = new List<Product>();
        for (var page = 1; ; page++)
        {
            var response = await SendAsync<ProductResponse[]>(HttpMethod.Get,
                $"product_families/handle:{family}/products.json?page={page}&per_page={PageSize}", null, cancellationToken);
            foreach (var item in response)
            {
                products.Add(item.Product);
            }

            if (response.Length < PageSize)
            {
                return products;
            }
        }
    }

    public async Task<Customer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await LookupAsync<CustomerResponse>("customers", reference, cancellationToken);
        return response?.Customer;
    }

    public async Task<Customer> CreateCustomerAsync(string reference, string email, string name, CancellationToken cancellationToken)
    {
        var request = new
        {
            Customer = new { FirstName = name, LastName = "Shopper", Email = email, Reference = reference },
            UniquenessToken = reference
        };
        var response = await SendAsync<CustomerResponse>(HttpMethod.Post, "customers.json", request, cancellationToken);
        return response.Customer;
    }

    public async Task<Subscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await LookupAsync<SubscriptionResponse>("subscriptions", reference, cancellationToken);
        return response?.Subscription;
    }

    public async Task<Subscription> CreateSubscriptionAsync(long customerId, string productHandle, string reference,
        string paymentCollectionMethod, CancellationToken cancellationToken)
    {
        var request = new
        {
            Subscription = new { CustomerId = customerId, ProductHandle = productHandle, Reference = reference, PaymentCollectionMethod = paymentCollectionMethod },
            UniquenessToken = reference
        };
        var response = await SendAsync<SubscriptionResponse>(HttpMethod.Post, "subscriptions.json", request, cancellationToken);
        return response.Subscription;
    }

    public Task<SubscriptionResponse[]> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken) =>
        SendAsync<SubscriptionResponse[]>(HttpMethod.Get, $"customers/{customerId}/subscriptions.json", null, cancellationToken);

    private async Task<T?> LookupAsync<T>(string collection, string reference, CancellationToken cancellationToken) where T : class
    {
        try
        {
            return await SendAsync<T>(HttpMethod.Get, $"{collection}/lookup.json?reference={Uri.EscapeDataString(reference)}",
                null, cancellationToken);
        }
        catch (MaxioBillingException ex) when (ex.UpstreamStatus == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<T> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken cancellationToken) where T : class
    {
        if (_http.BaseAddress is not { } baseAddress || string.IsNullOrWhiteSpace(_options.ApiKey) ||
            string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
        {
            throw new MaxioBillingException(HttpStatusCode.ServiceUnavailable);
        }

        // Route paths are relative to the configured API prefix, including for overrides without a trailing slash.
        using var request = new HttpRequestMessage(method, baseAddress.AbsoluteUri.TrimEnd('/') + "/" + path);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes(_options.ApiKey + ":X"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: Json);
        }

        try
        {
            using var response = await _http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var retry = response.Headers.RetryAfter;
                throw new MaxioBillingException(response.StatusCode, retry?.Delta ?? (retry?.Date - DateTimeOffset.UtcNow));
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken) ?? throw new MaxioBillingException();
        }
        catch (HttpRequestException)
        {
            throw new MaxioBillingException();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MaxioBillingException();
        }
        catch (JsonException)
        {
            throw new MaxioBillingException();
        }
    }

    internal sealed record SiteResponse([property: JsonRequired] Site Site);
    internal sealed record Site([property: JsonRequired] string Currency, bool RelationshipInvoicingEnabled);
    internal sealed record ProductResponse([property: JsonRequired] Product Product);
    internal sealed record Product(string? Handle, string Name, string? Description, long PriceInCents,
        int Interval, string IntervalUnit, DateTimeOffset? ArchivedAt, bool RequireCreditCard, bool RequireShippingAddress);
    internal sealed record CustomerResponse([property: JsonRequired] Customer Customer);
    internal sealed record Customer([property: JsonRequired] long Id);
    internal sealed record SubscriptionResponse([property: JsonRequired] Subscription Subscription);
    internal sealed record Subscription(long Id, Customer Customer, Product? Product, long? ProductPriceInCents,
        string Currency, string State, DateTimeOffset? NextAssessmentAt);
}

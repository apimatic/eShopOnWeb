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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioClient
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly HttpClient _http;
    private readonly ILogger<MaxioClient> _logger;
    private readonly string _family;
    private Site? _site;

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        var settings = options.Value;
        _family = settings.ProductFamilyHandle;
        var address = settings.GetBaseAddress();
        if (address == null || string.IsNullOrWhiteSpace(settings.ApiKey) || string.IsNullOrWhiteSpace(_family))
        {
            logger.LogError("Missing or invalid Maxio configuration");
            throw new BillingException(BillingFailure.Unavailable);
        }

        _logger = logger;
        _http = http;
        _http.BaseAddress = address;
        _http.Timeout = TimeSpan.FromSeconds(15);
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes(settings.ApiKey + ":x"));
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
    }

    internal async Task<Site> ReadSiteAsync(CancellationToken token)
    {
        // This typed client is scoped to one billing operation. Share the same
        // site settings between price validation and invoice collection.
        if (_site != null)
        {
            return _site;
        }
        var response = await SendAsync<SiteResponse>("site.json", token);
        if (string.IsNullOrWhiteSpace(response?.Site?.Currency))
        {
            throw new BillingException(BillingFailure.InvalidResponse);
        }
        _site = response.Site;
        return _site;
    }

    internal async Task<List<Product>> ListProductsAsync(CancellationToken token)
    {
        const int pageSize = 200;
        var path = $"product_families/handle:{Uri.EscapeDataString(_family)}/products.json";
        var products = new List<Product>();
        for (var page = 1; ; page++)
        {
            var results = await SendAsync<ProductResponse[]>($"{path}?page={page}&per_page={pageSize}", token);
            foreach (var item in results!)
            {
                var product = item?.Product ?? throw new BillingException(BillingFailure.InvalidResponse);
                if (product.ProductFamily?.Handle == _family && product.ArchivedAt == null &&
                    !string.IsNullOrWhiteSpace(product.Handle) && !product.RequireCreditCard &&
                    !product.RequireBillingAddress && !product.RequireShippingAddress)
                {
                    products.Add(product);
                }
            }

            if (results.Length < pageSize)
            {
                return products;
            }
        }
    }

    internal async Task<Customer?> FindCustomerAsync(string reference, CancellationToken token)
    {
        var result = await SendAsync<CustomerResponse>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", token, allowMissing: true);
        return result == null ? null : CheckCustomer(result.Customer, reference);
    }

    internal async Task<Customer> CreateCustomerAsync(string reference, string email, CancellationToken token)
    {
        // IdentityUser has no given/family names. Both fields are required by Create-Customer.
        var request = new CreateCustomerRequest(new CreateCustomer("eShop", "Shopper", email, reference));
        var result = await SendAsync<CustomerResponse>("customers.json", token, request);
        return CheckCustomer(result!.Customer, reference);
    }

    private static Customer CheckCustomer(Customer customer, string reference) =>
        customer is { Id: > 0 } && customer.Reference == reference
            ? customer : throw new BillingException(BillingFailure.InvalidResponse);

    internal async Task<SubscriptionResponse[]> ListSubscriptionsAsync(long customerId, CancellationToken token) =>
        (await SendAsync<SubscriptionResponse[]>($"customers/{customerId}/subscriptions.json", token))!;

    internal async Task<Subscription> CreateSubscriptionAsync(long customerId, string handle, CancellationToken token)
    {
        // Collection-Method.yaml distinguishes relationship invoicing from legacy statements.
        // Automatic collection can require a card even on a card-optional product.
        var site = await ReadSiteAsync(token);
        var method = site.RelationshipInvoicingEnabled ? "remittance" : "invoice";
        var request = new CreateSubscriptionRequest(
            new CreateSubscription(customerId, handle, $"eshop-{customerId}-{handle}", method));
        var result = await SendAsync<SubscriptionResponse>("subscriptions.json", token, request);
        return result!.Subscription;
    }

    private async Task<T?> SendAsync<T>(string path, CancellationToken token, object? body = null,
        bool allowMissing = false) where T : class
    {
        // Preserve a configured base path even if the override omits its trailing slash.
        var prefix = _http.BaseAddress!.AbsoluteUri;
        var url = prefix.EndsWith('/') ? prefix + path : prefix + "/" + path;
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, url);
        if (body != null)
        {
            request.Content = JsonContent.Create(body, options: Json);
        }

        try
        {
            using var response = await _http.SendAsync(request, token);
            if (allowMissing && response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Maxio {Method} for {Resource} returned HTTP {Status}",
                    request.Method, typeof(T).Name, (int)response.StatusCode);
                if (response.StatusCode == HttpStatusCode.UnprocessableEntity && body != null)
                {
                    var error = await ReadJsonAsync<ErrorResponse>(response, token);
                    if (error.Errors.ValueKind == JsonValueKind.Array ||
                        (body is CreateCustomerRequest && error.Errors.ValueKind == JsonValueKind.Object))
                    {
                        throw new BillingException(BillingFailure.Rejected);
                    }
                }
                throw new BillingException(response.StatusCode == HttpStatusCode.TooManyRequests ||
                    (int)response.StatusCode >= 500 ? BillingFailure.Unavailable : BillingFailure.InvalidResponse);
            }

            return await ReadJsonAsync<T>(response, token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new BillingException(BillingFailure.Timeout);
        }
        catch (HttpRequestException)
        {
            throw new BillingException(BillingFailure.Unavailable);
        }
        catch (JsonException)
        {
            throw new BillingException(BillingFailure.InvalidResponse);
        }
    }

    private static async Task<T> ReadJsonAsync<T>(HttpResponseMessage response, CancellationToken token)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        return await JsonSerializer.DeserializeAsync<T>(stream, Json, token)
            ?? throw new BillingException(BillingFailure.InvalidResponse);
    }
}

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
    private readonly MaxioOptions _options;

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        _http = http;
        _logger = logger;
        _options = options.Value;
        _http.BaseAddress = _options.GetBaseAddress();
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ApiKey}:x"));
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
    }

    internal async Task<Site> GetSiteAsync(CancellationToken ct)
    {
        var response = await SendAsync<SiteResponse>("site.json", ct);
        if (string.IsNullOrWhiteSpace(response?.Site?.Currency))
            throw new BillingException(BillingError.InvalidResponse);

        return response.Site;
    }

    internal async Task<List<Product>> GetProductsAsync(CancellationToken ct)
    {
        const int pageSize = 200;
        var family = Uri.EscapeDataString(_options.ProductFamilyHandle ?? "");
        var products = new List<Product>();
        for (var page = 1; ; page++)
        {
            var path = $"product_families/handle:{family}/products.json?page={page}&per_page={pageSize}";
            var items = await SendAsync<ProductResponse[]>(path, ct);
            foreach (var item in items!)
                products.Add(item?.Product ?? throw new BillingException(BillingError.InvalidResponse));

            if (items.Length < pageSize)
                return products;
        }
    }

    internal async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var result = await SendAsync<CustomerResponse>(path, ct, allowMissing: true);
        return result == null ? null : CheckCustomer(result.Customer, reference);
    }

    internal async Task<Customer> CreateCustomerAsync(CreateCustomer customer, CancellationToken ct)
    {
        var result = await SendAsync<CustomerResponse>("customers.json", ct, new { customer });
        return CheckCustomer(result?.Customer, customer.Reference);
    }

    private static Customer CheckCustomer(Customer? customer, string reference) =>
        customer is { Id: > 0 } && customer.Reference == reference
            ? customer : throw new BillingException(BillingError.InvalidResponse);

    internal async Task<SubscriptionResponse[]> GetSubscriptionsAsync(long customerId, CancellationToken ct) =>
        (await SendAsync<SubscriptionResponse[]>($"customers/{customerId}/subscriptions.json", ct))!;

    internal async Task<Subscription> CreateSubscriptionAsync(CreateSubscription subscription, CancellationToken ct)
    {
        var result = await SendAsync<SubscriptionResponse>("subscriptions.json", ct, new { subscription });
        return result?.Subscription ?? throw new BillingException(BillingError.InvalidResponse);
    }

    private async Task<T?> SendAsync<T>(string path, CancellationToken ct, object? body = null,
        bool allowMissing = false) where T : class
    {
        if (_http.BaseAddress == null || string.IsNullOrWhiteSpace(_options.ApiKey)
            || string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
            throw new BillingException(BillingError.Unavailable);

        // Preserve a configured base path even if BaseUrl has no trailing slash.
        var prefix = _http.BaseAddress.AbsoluteUri;
        var address = prefix.EndsWith('/') ? prefix + path : prefix + "/" + path;
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, address);
        if (body != null)
            request.Content = JsonContent.Create(body, options: Json);

        try
        {
            using var response = await _http.SendAsync(request, ct);
            if (allowMissing && response.StatusCode == HttpStatusCode.NotFound)
                return null;

            if (!response.IsSuccessStatusCode)
            {
                // Both Customer-Error-Response and Error-List-Response may contain private data.
                // Reconcile by reference, never by matching or forwarding their free-text errors.
                _logger.LogWarning("Maxio {Method} for {Resource} returned HTTP {Status}",
                    request.Method, typeof(T).Name, (int)response.StatusCode);
                throw new BillingException(response.StatusCode switch
                {
                    HttpStatusCode.UnprocessableEntity when body != null => BillingError.Rejected,
                    HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError => BillingError.Unavailable,
                    _ => BillingError.InvalidResponse
                });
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

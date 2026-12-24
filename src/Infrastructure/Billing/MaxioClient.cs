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

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>Advanced Billing operations from maxio-spec/maxio/openapi.yaml.</summary>
public sealed class MaxioClient
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly HttpClient _http;
    private readonly ILogger<MaxioClient> _logger;
    internal string FamilyHandle { get; }

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        _http = http;
        _logger = logger;
        var settings = options.Value;
        FamilyHandle = settings.ProductFamilyHandle;
        _http.BaseAddress = settings.GetBaseAddress();
        _http.Timeout = TimeSpan.FromSeconds(20);
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{settings.ApiKey}:x"));
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
    }

    internal async Task<List<Product>> ListProductsAsync(CancellationToken ct)
    {
        const int pageSize = 200;
        var products = new List<Product>();
        var family = Uri.EscapeDataString(FamilyHandle);
        for (var page = 1; ; page++)
        {
            // Bound the work if a misconfigured gateway keeps returning the same full page.
            if (page > 100) throw new BillingException(BillingFailure.InvalidResponse);
            var path = $"product_families/handle:{family}/products.json?page={page}&per_page={pageSize}";
            var batch = await SendAsync<ProductResponse[]>(path, ct);
            foreach (var item in batch!)
            {
                products.Add(item?.Product ?? throw new BillingException(BillingFailure.InvalidResponse));
            }
            if (batch.Length < pageSize) return products;
        }
    }

    internal async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var result = await SendAsync<CustomerResponse>(path, ct, allowNotFound: true);
        return result == null ? null : VerifyCustomer(result.Customer, reference);
    }

    internal async Task<Customer> CreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        // Identity has no given/family names. Maxio requires both; don't infer a legal name from email.
        var body = new { customer = new { first_name = "eShop", last_name = "Shopper", email, reference } };
        var result = await SendAsync<CustomerResponse>("customers.json", ct, body);
        return VerifyCustomer(result!.Customer, reference);
    }

    private static Customer VerifyCustomer(Customer? customer, string reference) =>
        customer is { Id: > 0 } && customer.Reference == reference
            ? customer : throw new BillingException(BillingFailure.InvalidResponse);

    internal async Task<SubscriptionResponse[]> ListSubscriptionsAsync(long customerId, CancellationToken ct) =>
        (await SendAsync<SubscriptionResponse[]>($"customers/{customerId}/subscriptions.json", ct))!;

    internal async Task<Subscription> CreateSubscriptionAsync(Customer customer, string handle, CancellationToken ct)
    {
        var body = new
        {
            subscription = new
            {
                customer_id = customer.Id,
                product_handle = handle,
                // Card-free signup must invoice the balance instead of attempting an automatic charge.
                payment_collection_method = "remittance",
                reference = $"{customer.Reference}:{handle}"
            }
        };
        var result = await SendAsync<SubscriptionResponse>("subscriptions.json", ct, body);
        return result!.Subscription ?? throw new BillingException(BillingFailure.InvalidResponse);
    }

    private async Task<T?> SendAsync<T>(string path, CancellationToken ct, object? body = null, bool allowNotFound = false)
        where T : class
    {
        // Append rather than resolving a relative URI against a possibly slashless override path.
        var address = _http.BaseAddress!.AbsoluteUri;
        var url = address.EndsWith('/') ? address + path : address + "/" + path;
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, url);
        if (body != null)
        {
            ct.ThrowIfCancellationRequested();
            // Once dispatched, finish the write under the enrollment lock even if the
            // shopper disconnects. HttpClient's timeout still bounds the operation.
            ct = CancellationToken.None;
            request.Content = JsonContent.Create(body, options: Json);
        }
        try
        {
            using var response = await _http.SendAsync(request, ct);
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound) return null;
            if (response.StatusCode == HttpStatusCode.UnprocessableEntity && body != null)
            {
                var error = await response.Content.ReadFromJsonAsync<ErrorResponse>(Json, ct);
                if (error?.Errors.ValueKind == JsonValueKind.Array ||
                    (typeof(T) == typeof(CustomerResponse) && error?.Errors.ValueKind == JsonValueKind.Object &&
                     error.Errors.TryGetProperty("customer", out _)))
                    throw new BillingException(BillingFailure.Rejected);
                throw new BillingException(BillingFailure.InvalidResponse);
            }
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Maxio returned HTTP {Status} for {Operation}", (int)response.StatusCode, typeof(T).Name);
                throw new BillingException(response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout ||
                    (int)response.StatusCode >= 500 ? BillingFailure.Unavailable : BillingFailure.InvalidResponse);
            }
            return await response.Content.ReadFromJsonAsync<T>(Json, ct)
                ?? throw new BillingException(BillingFailure.InvalidResponse);
        }
        catch (JsonException)
        {
            throw new BillingException(BillingFailure.InvalidResponse);
        }
        catch (HttpRequestException)
        {
            throw new BillingException(BillingFailure.Unavailable);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(BillingFailure.Unavailable);
        }
    }
}

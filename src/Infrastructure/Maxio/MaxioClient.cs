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

// Operations and envelopes: maxio-spec/maxio/openapi.yaml. Never log URLs, bodies or credentials.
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
        _http.MaxResponseContentBufferSize = 8 * 1024 * 1024;
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{settings.ApiKey}:x"));
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
    }

    internal async Task<string> GetCurrencyAsync(CancellationToken ct)
    {
        var response = await SendAsync<SiteResponse>("site.json", ct);
        return response.Site?.Currency ?? throw new BillingException(BillingFailure.InvalidResponse);
    }

    internal async Task<List<Product>> ListProductsAsync(CancellationToken ct)
    {
        const int pageSize = 100;
        var products = new List<Product>();
        for (var page = 1; ; page++)
        {
            var path = $"product_families/handle:{Uri.EscapeDataString(FamilyHandle)}/products.json?page={page}&per_page={pageSize}";
            var batch = await SendAsync<ProductResponse[]>(path, ct);
            foreach (var item in batch)
            {
                var product = item?.Product ?? throw new BillingException(BillingFailure.InvalidResponse);
                if (product.ArchivedAt == null && !product.RequireCreditCard && !string.IsNullOrWhiteSpace(product.Handle)
                    && (product.ProductFamily?.Handle == null || product.ProductFamily.Handle == FamilyHandle))
                    products.Add(product);
            }

            if (batch.Length < pageSize) return products;
        }
    }

    internal async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var response = await SendOrNotFoundAsync<CustomerResponse>(path, ct);
        return response == null ? null : CheckCustomer(response.Customer, reference);
    }

    internal async Task<Customer> CreateCustomerAsync(BillingCustomer shopper, string reference, CancellationToken ct)
    {
        var body = new { customer = new { shopper.FirstName, shopper.LastName, shopper.Email, reference } };
        var response = await SendAsync<CustomerResponse>("customers.json", ct, body);
        return CheckCustomer(response.Customer, reference);
    }

    private static Customer CheckCustomer(Customer? customer, string reference) =>
        customer is { Id: > 0 } && customer.Reference == reference ? customer : throw new BillingException(BillingFailure.InvalidResponse);

    internal Task<SubscriptionResponse[]> ListSubscriptionsAsync(Customer customer, CancellationToken ct) =>
        SendAsync<SubscriptionResponse[]>($"customers/{customer.Id}/subscriptions.json", ct);

    internal Task<SubscriptionResponse> CreateSubscriptionAsync(Customer customer, string handle, string reference, CancellationToken ct)
    {
        // Cardless signup: invoice the balance rather than attempting an automatic charge.
        var body = new
        {
            subscription = new { customer_id = customer.Id, product_handle = handle, reference, payment_collection_method = "remittance" }
        };
        return SendAsync<SubscriptionResponse>("subscriptions.json", ct, body);
    }

    private async Task<T> SendAsync<T>(string path, CancellationToken ct, object? body = null) where T : class =>
        await SendOrNotFoundAsync<T>(path, ct, body) ?? throw new BillingException(BillingFailure.InvalidResponse);

    private async Task<T?> SendOrNotFoundAsync<T>(string path, CancellationToken ct, object? body = null) where T : class
    {
        // Append to the entire override, including any path prefix even without a trailing slash.
        var url = _http.BaseAddress!.AbsoluteUri.TrimEnd('/') + "/" + path;
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, url);
        if (body != null) request.Content = JsonContent.Create(body, options: Json);

        try
        {
            using var response = await _http.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.NotFound) return null;

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Maxio {Method} for {Envelope} returned {Status}", request.Method, typeof(T).Name, (int)response.StatusCode);
                if (response.StatusCode == HttpStatusCode.UnprocessableEntity && body != null)
                {
                    var error = await response.Content.ReadFromJsonAsync<ErrorResponse>(Json, ct);
                    if (error?.Errors.ValueKind == JsonValueKind.Array ||
                        (typeof(T) == typeof(CustomerResponse) && error?.Errors.ValueKind == JsonValueKind.Object))
                        throw new BillingException(BillingFailure.Rejected);
                }

                throw new BillingException(response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500
                    ? BillingFailure.Unavailable : BillingFailure.InvalidResponse);
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw new BillingException(BillingFailure.InvalidResponse);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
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

    // Error-List-Response.errors is an array. Customer-Error-Response also permits an object.
    // Validation text can include private data; never propagate it into the public response.
    private sealed record ErrorResponse(JsonElement Errors);
}

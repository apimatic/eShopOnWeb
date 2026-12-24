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

// Operations from maxio-spec/maxio/openapi.yaml. Never forward response bodies, URLs or credentials to logs.
public sealed class MaxioApi
{
    private static readonly JsonSerializerOptions _json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly HttpClient _http;
    private readonly ILogger<MaxioApi> _logger;
    internal string FamilyHandle { get; }

    public MaxioApi(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioApi> logger)
    {
        _logger = logger;
        _http = http;
        var settings = options.Value;
        _http.BaseAddress = settings.GetBaseAddress();
        _http.Timeout = TimeSpan.FromSeconds(15);
        _http.MaxResponseContentBufferSize = 8 * 1024 * 1024;
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{settings.ApiKey}:x"));
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        FamilyHandle = settings.ProductFamilyHandle!;
    }

    // listProductsForProductFamily accepts a handle directly, including the literal handle: prefix.
    internal async Task<List<Product>> ListProductsAsync(CancellationToken token)
    {
        const int pageSize = 200;
        var products = new List<Product>();
        var path = $"product_families/handle:{Uri.EscapeDataString(FamilyHandle)}/products.json";
        for (var page = 1; ; page++)
        {
            var batch = await SendAsync<ProductResponse[]>($"{path}?page={page}&per_page={pageSize}", null, token);
            foreach (var item in batch)
                products.Add(item?.Product ?? throw new BillingException(BillingFailure.InvalidResponse));
            if (batch.Length < pageSize) return products;
        }
    }

    internal async Task<Customer?> LookupCustomerAsync(string reference, CancellationToken token)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        using var response = await SendAsync(path, null, token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        return (await ReadAsync<CustomerResponse>(response, token)).Customer
            ?? throw new BillingException(BillingFailure.InvalidResponse);
    }

    internal async Task<Customer> CreateCustomerAsync(string reference, string email, CancellationToken token)
    {
        // Identity stores no personal names; use neutral labels for Maxio's two required fields.
        var body = new { Customer = new { Reference = reference, Email = email, FirstName = "eShop", LastName = "Shopper" } };
        return (await SendAsync<CustomerResponse>("customers.json", body, token)).Customer
            ?? throw new BillingException(BillingFailure.InvalidResponse);
    }

    internal Task<SubscriptionResponse[]> ListCustomerSubscriptionsAsync(long customerId, CancellationToken token) =>
        SendAsync<SubscriptionResponse[]>($"customers/{customerId}/subscriptions.json", null, token);

    internal async Task<Subscription> CreateSubscriptionAsync(long customerId, string handle, string reference, CancellationToken token)
    {
        var body = new
        {
            Subscription = new { CustomerId = customerId, ProductHandle = handle, Reference = reference, PaymentCollectionMethod = "remittance" }
        };
        return (await SendAsync<SubscriptionResponse>("subscriptions.json", body, token)).Subscription
            ?? throw new BillingException(BillingFailure.InvalidResponse);
    }

    private async Task<T> SendAsync<T>(string path, object? body, CancellationToken token)
    {
        using var response = await SendAsync(path, body, token);
        return await ReadAsync<T>(response, token);
    }

    private async Task<HttpResponseMessage> SendAsync(string path, object? body, CancellationToken token)
    {
        // Preserve a configured base path even when the override has no trailing slash.
        var url = $"{_http.BaseAddress!.AbsoluteUri.TrimEnd('/')}/{path}";
        try
        {
            if (body == null) return await _http.GetAsync(url, token);

            // Once dispatched, keep the enrollment lock until the write finishes or HttpClient times out.
            // A browser disconnect must not let a second click race an in-flight signup.
            token.ThrowIfCancellationRequested();
            return await _http.PostAsJsonAsync(url, body, _json, CancellationToken.None);
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !token.IsCancellationRequested))
        {
            _logger.LogWarning("Maxio transport failure: {ErrorType}", ex.GetType().Name);
            throw new BillingException(BillingFailure.Unavailable);
        }
    }

    private async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken token)
    {
        try
        {
            if (response.IsSuccessStatusCode)
                return await response.Content.ReadFromJsonAsync<T>(_json, token) ?? throw new JsonException();

            _logger.LogWarning("Maxio returned HTTP {StatusCode} for {Operation}", (int)response.StatusCode, typeof(T).Name);
            if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                var error = await response.Content.ReadFromJsonAsync<ErrorResponse>(_json, token);
                if (error?.Errors.ValueKind == JsonValueKind.Array ||
                    (typeof(T) == typeof(CustomerResponse) && error?.Errors.ValueKind == JsonValueKind.Object &&
                     error.Errors.TryGetProperty("customer", out _)))
                    throw new BillingException(BillingFailure.Rejected);
            }

            throw new BillingException((int)response.StatusCode >= 500 || response.StatusCode == HttpStatusCode.TooManyRequests
                ? BillingFailure.Unavailable : BillingFailure.InvalidResponse);
        }
        catch (JsonException)
        {
            throw new BillingException(BillingFailure.InvalidResponse);
        }
    }
}

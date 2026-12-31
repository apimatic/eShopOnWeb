using System;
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

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

internal sealed class MaxioClient
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly HttpClient _http;
    private readonly MaxioOptions _options;
    private readonly ILogger _logger;

    public MaxioClient(HttpClient http, MaxioOptions options, ILogger logger)
    {
        _http = http;
        _options = options;
        _logger = logger;
    }

    public Task<SiteResponse> ReadSiteAsync(CancellationToken ct) =>
        GetAsync<SiteResponse>("site.json", ct);

    public Task<ProductResponse[]> ListProductsAsync(int page, int pageSize, CancellationToken ct) =>
        GetAsync<ProductResponse[]>($"product_families/handle:{Uri.EscapeDataString(_options.ProductFamilyHandle)}" +
            $"/products.json?page={page}&per_page={pageSize}&include_archived=false", ct);

    public Task<CustomerResponse?> FindCustomerAsync(string reference, CancellationToken ct) =>
        SendAsync<CustomerResponse>($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}",
            null, ct, allowMissing: true);

    public Task<CustomerResponse> CreateCustomerAsync(CreateCustomer customer, CancellationToken ct) =>
        PostAsync<CustomerResponse>("customers.json", new CreateCustomerRequest(customer), ct);

    public Task<SubscriptionResponse[]> ListSubscriptionsAsync(long customerId, CancellationToken ct) =>
        GetAsync<SubscriptionResponse[]>($"customers/{customerId}/subscriptions.json", ct);

    public Task<SubscriptionResponse> CreateSubscriptionAsync(CreateSubscription subscription, CancellationToken ct) =>
        PostAsync<SubscriptionResponse>("subscriptions.json", new CreateSubscriptionRequest(subscription), ct);

    private async Task<T> GetAsync<T>(string path, CancellationToken ct) where T : class =>
        await SendAsync<T>(path, null, ct) ?? throw new BillingException(BillingFailure.InvalidResponse);

    private async Task<T> PostAsync<T>(string path, object body, CancellationToken ct) where T : class =>
        await SendAsync<T>(path, body, ct) ?? throw new BillingException(BillingFailure.InvalidResponse);

    private async Task<T?> SendAsync<T>(string path, object? body, CancellationToken ct, bool allowMissing = false)
        where T : class
    {
        var address = _options.GetBaseAddress();
        // Keep any path prefix in the override, with or without a final slash.
        var url = address.AbsoluteUri + (address.AbsoluteUri.EndsWith('/') ? "" : "/") + path;
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, url);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes(_options.ApiKey + ":x")));
        if (body != null)
            request.Content = JsonContent.Create(body, options: Json);

        try
        {
            using var response = await _http.SendAsync(request, ct);
            if (response.IsSuccessStatusCode)
                return await response.Content.ReadFromJsonAsync<T>(Json, ct)
                    ?? throw new BillingException(BillingFailure.InvalidResponse);

            if (allowMissing && response.StatusCode == HttpStatusCode.NotFound)
                return null;

            _logger.LogWarning("Maxio {Method} for {Resource} returned {StatusCode}",
                request.Method, typeof(T).Name, (int)response.StatusCode);

            if (body != null && response.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                var error = await response.Content.ReadFromJsonAsync<ErrorResponse>(Json, ct);
                if (error?.Errors.ValueKind == JsonValueKind.Array ||
                    (body is CreateCustomerRequest && error?.Errors.ValueKind == JsonValueKind.Object &&
                     error.Errors.TryGetProperty("customer", out _)))
                    throw new BillingException(BillingFailure.Rejected);
            }

            throw new BillingException(response.StatusCode switch
            {
                HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable => BillingFailure.Unavailable,
                HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout => BillingFailure.Timeout,
                _ => BillingFailure.InvalidResponse
            });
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
}

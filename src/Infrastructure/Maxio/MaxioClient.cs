using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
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
    internal string FamilyHandle { get; }

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        options.Value.ConfigureClient(http);
        _http = http;
        _logger = logger;
        FamilyHandle = options.Value.ProductFamilyHandle;
    }

    internal Task<ProductResponse[]> ProductsAsync(int page, int pageSize, CancellationToken token) =>
        SendAsync<ProductResponse[]>(
            $"product_families/handle:{Uri.EscapeDataString(FamilyHandle)}/products.json?page={page}&per_page={pageSize}&include_archived=false",
            token);

    internal async Task<Customer?> FindCustomerAsync(string reference, CancellationToken token)
    {
        var response = await SendCoreAsync<CustomerResponse>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", token, allowNotFound: true);
        if (response == null) return null;
        return response.Customer ?? throw new BillingException(BillingFailure.InvalidResponse);
    }

    internal async Task<Customer> CreateCustomerAsync(string reference, string email, CancellationToken token)
    {
        // Identity stores no personal names. Use account labels, not invented personal data.
        var response = await SendAsync<CustomerResponse>("customers.json", token, new
        {
            customer = new { reference, email, first_name = "eShop", last_name = "Shopper" }
        });
        return response.Customer ?? throw new BillingException(BillingFailure.InvalidResponse);
    }

    internal Task<SubscriptionResponse[]> SubscriptionsAsync(long customerId, CancellationToken token) =>
        SendAsync<SubscriptionResponse[]>($"customers/{customerId}/subscriptions.json", token);

    internal async Task<MaxioSubscription> CreateSubscriptionAsync(long customerId, string handle, string reference, CancellationToken token)
    {
        var response = await SendAsync<SubscriptionResponse>("subscriptions.json", token, new
        {
            subscription = new { customer_id = customerId, product_handle = handle, reference, payment_collection_method = "remittance" }
        });
        return response.Subscription ?? throw new BillingException(BillingFailure.InvalidResponse);
    }

    private async Task<T> SendAsync<T>(string path, CancellationToken token, object? body = null) where T : class =>
        await SendCoreAsync<T>(path, token, body) ?? throw new BillingException(BillingFailure.InvalidResponse);

    private async Task<T?> SendCoreAsync<T>(string path, CancellationToken token, object? body = null, bool allowNotFound = false) where T : class
    {
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, path);
        if (body != null) request.Content = JsonContent.Create(body, options: Json);

        try
        {
            using var response = await _http.SendAsync(request, token);
            if (response.StatusCode == HttpStatusCode.NotFound && allowNotFound) return null;
            if (!response.IsSuccessStatusCode)
            {
                // Both 422 envelopes (Customer-Error-Response and Error-List-Response) may contain PII.
                // Never return or log their contents, request URLs, or authentication headers.
                _logger.LogWarning("Maxio {Method} returned {StatusCode}", request.Method, (int)response.StatusCode);
                throw new BillingException(response.StatusCode switch
                {
                    HttpStatusCode.UnprocessableEntity when body != null => BillingFailure.Rejected,
                    HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError => BillingFailure.Unavailable,
                    _ => BillingFailure.InvalidResponse
                });
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, token)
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
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new BillingException(BillingFailure.Unavailable);
        }
    }
}

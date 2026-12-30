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
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioClient(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly MaxioOptions _settings = options.Value;

    internal string FamilyHandle => !string.IsNullOrWhiteSpace(_settings.ProductFamilyHandle)
        ? _settings.ProductFamilyHandle
        : throw new BillingException(BillingFailure.Unavailable);

    internal Task<ProductResponse[]> ListProductsAsync(int page, int pageSize, CancellationToken ct) =>
        SendRequiredAsync<ProductResponse[]>($"product_families/handle:{Uri.EscapeDataString(FamilyHandle)}/products.json" +
            $"?page={page}&per_page={pageSize}&include_archived=false", null, ct);

    internal async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var result = await SendAsync<CustomerResponse>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", null, ct);
        if (result == null) return null;
        return result.Customer ?? throw new BillingException(BillingFailure.InvalidResponse);
    }

    internal async Task<Customer> CreateCustomerAsync(CreateCustomer customer, CancellationToken ct) =>
        (await SendRequiredAsync<CustomerResponse>("customers.json", new { customer }, ct)).Customer;

    internal Task<SubscriptionResponse[]> ListSubscriptionsAsync(long customerId, CancellationToken ct) =>
        SendRequiredAsync<SubscriptionResponse[]>($"customers/{customerId}/subscriptions.json", null, ct);

    internal async Task<MaxioSubscription> CreateSubscriptionAsync(CreateSubscription subscription, CancellationToken ct) =>
        (await SendRequiredAsync<SubscriptionResponse>("subscriptions.json", new { subscription }, ct)).Subscription;

    private Uri Address(string path)
    {
        var root = _settings.BaseUrl;
        if (string.IsNullOrWhiteSpace(root))
        {
            var site = _settings.Subdomain;
            if (string.IsNullOrEmpty(site) || Uri.CheckHostName(site) != UriHostNameType.Dns || site.Contains('.'))
                throw new BillingException(BillingFailure.Unavailable);

            root = $"https://{site}.chargify.com";
        }

        // Keep any path prefix even when BaseUrl has no trailing slash.
        if (string.IsNullOrWhiteSpace(_settings.ApiKey) || string.IsNullOrWhiteSpace(_settings.ProductFamilyHandle) ||
            !Uri.TryCreate(root.TrimEnd('/') + "/" + path, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            throw new BillingException(BillingFailure.Unavailable);

        return uri;
    }

    private async Task<T> SendRequiredAsync<T>(string path, object? body, CancellationToken ct) where T : class =>
        await SendAsync<T>(path, body, ct) ?? throw new BillingException(BillingFailure.InvalidResponse);

    private async Task<T?> SendAsync<T>(string path, object? body, CancellationToken ct) where T : class
    {
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, Address(path));
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_settings.ApiKey}:x"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body != null)
            request.Content = JsonContent.Create(body, options: Json);

        try
        {
            using var response = await http.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return null;

            if (!response.IsSuccessStatusCode)
            {
                // Customer-Error-Response and Error-List-Response can contain personal data.
                // Never log or forward their contents, even when the body is not JSON.
                logger.LogWarning("Maxio {Method} returned HTTP {Status}", request.Method, (int)response.StatusCode);
                throw new BillingException(response.StatusCode switch
                {
                    HttpStatusCode.UnprocessableEntity when body != null =>
                        await ReadRejectionAsync(response.Content, typeof(T) == typeof(CustomerResponse), ct),
                    HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable => BillingFailure.Unavailable,
                    _ => BillingFailure.InvalidResponse
                });
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, ct)
                ?? throw new BillingException(BillingFailure.InvalidResponse);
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

    private static async Task<BillingFailure> ReadRejectionAsync(HttpContent content, bool customer, CancellationToken ct)
    {
        // Error-List-Response.errors is a string array. Customer-Error-Response also permits { customer: ... }.
        var error = await content.ReadFromJsonAsync<JsonElement>(Json, ct);
        if (error.ValueKind == JsonValueKind.Object && error.TryGetProperty("errors", out var errors))
        {
            if (errors.ValueKind == JsonValueKind.Array ||
                (customer && errors.ValueKind == JsonValueKind.Object && errors.TryGetProperty("customer", out _)))
                return BillingFailure.Rejected;
        }
        return BillingFailure.InvalidResponse;
    }
}

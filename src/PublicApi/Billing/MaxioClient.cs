using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed class MaxioClient(HttpClient http, ILogger<MaxioClient> logger)
{
    private static readonly JsonSerializerOptions WireJson = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    public Task<MaxioFamilyEnvelope?> FindFamilyAsync(string handle, CancellationToken ct) =>
        GetOptionalAsync<MaxioFamilyEnvelope>($"product_families/handle:{Uri.EscapeDataString(handle)}.json", "find family", ct);

    public Task<MaxioProductEnvelope[]> ListProductsAsync(long familyId, int page, int perPage, CancellationToken ct) =>
        SendAsync<MaxioProductEnvelope[]>(HttpMethod.Get,
            FormattableString.Invariant($"product_families/{familyId}/products.json?page={page}&per_page={perPage}&include_archived=false"),
            "list products", ct);

    public Task<MaxioSiteEnvelope> ReadSiteAsync(CancellationToken ct) =>
        SendAsync<MaxioSiteEnvelope>(HttpMethod.Get, "site.json", "read site", ct);

    public Task<MaxioProductEnvelope?> FindProductAsync(string handle, CancellationToken ct) =>
        GetOptionalAsync<MaxioProductEnvelope>($"products/handle/{Uri.EscapeDataString(handle)}.json", "find product", ct);

    public Task<MaxioCustomerEnvelope?> FindCustomerAsync(string reference, CancellationToken ct) =>
        GetOptionalAsync<MaxioCustomerEnvelope>($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", "find customer", ct);

    public Task<MaxioCustomerEnvelope> CreateCustomerAsync(string email, string reference, CancellationToken ct) =>
        SendAsync<MaxioCustomerEnvelope>(HttpMethod.Post, "customers.json", "create customer", ct,
            new { customer = new { FirstName = "eShopOnWeb", LastName = "Shopper", email, reference } });

    public Task<MaxioSubscriptionEnvelope?> FindSubscriptionAsync(string reference, CancellationToken ct) =>
        GetOptionalAsync<MaxioSubscriptionEnvelope>($"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", "find subscription", ct);

    public Task<MaxioSubscriptionEnvelope> CreateSubscriptionAsync(string handle, long customerId, string reference, CancellationToken ct) =>
        SendAsync<MaxioSubscriptionEnvelope>(HttpMethod.Post, "subscriptions.json", "create subscription", ct,
            new { subscription = new { ProductHandle = handle, CustomerId = customerId, PaymentCollectionMethod = "remittance", reference } });

    public Task<MaxioSubscriptionEnvelope[]> ListSubscriptionsAsync(long customerId, CancellationToken ct) =>
        SendAsync<MaxioSubscriptionEnvelope[]>(HttpMethod.Get,
            FormattableString.Invariant($"customers/{customerId}/subscriptions.json"), "list subscriptions", ct);

    private async Task<T?> GetOptionalAsync<T>(string path, string operation, CancellationToken ct) where T : class
    {
        try
        {
            return await SendAsync<T>(HttpMethod.Get, path, operation, ct);
        }
        catch (MaxioException ex) when (ex.UpstreamStatus == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<T> SendAsync<T>(HttpMethod method, string path, string operation, CancellationToken ct, object? body = null)
    {
        if (http.BaseAddress is null || http.DefaultRequestHeaders.Authorization is null)
            throw new MaxioException("Billing is not configured.", statusCode: 503);

        // Preserve any path prefix on the configured base, with or without its trailing slash.
        using var request = new HttpRequestMessage(method, http.BaseAddress.AbsoluteUri.TrimEnd('/') + "/" + path);
        if (body is not null) request.Content = JsonContent.Create(body, options: WireJson);

        try
        {
            using var response = await http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode != HttpStatusCode.NotFound)
                    logger.LogWarning("Maxio could not {Operation}: HTTP {StatusCode}.", operation, (int)response.StatusCode);
                var status = response.StatusCode;
                if (method == HttpMethod.Post && status == HttpStatusCode.UnprocessableEntity)
                    throw new MaxioException("Maxio declined the billing request.", 422, status);
                if ((int)status >= 500 || status == HttpStatusCode.TooManyRequests || status == HttpStatusCode.RequestTimeout)
                    throw new MaxioException("Billing is temporarily unavailable. You can retry safely.", 503, status);
                throw new MaxioException("Maxio could not complete the billing request.", 502, status);
            }

            return await response.Content.ReadFromJsonAsync<T>(WireJson, ct)
                ?? throw MaxioException.InvalidResponse();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Maxio timed out while trying to {Operation}.", operation);
            throw new MaxioException("Billing is temporarily unavailable. You can retry safely.", 503);
        }
        catch (HttpRequestException)
        {
            logger.LogWarning("A transport error prevented Maxio from completing {Operation}.", operation);
            throw new MaxioException("Billing is temporarily unavailable. You can retry safely.", 503);
        }
        catch (JsonException)
        {
            logger.LogWarning("Maxio returned invalid JSON while trying to {Operation}.", operation);
            throw MaxioException.InvalidResponse();
        }
    }
}

internal sealed class MaxioException(string message, int statusCode, HttpStatusCode? upstreamStatus = null) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    public HttpStatusCode? UpstreamStatus { get; } = upstreamStatus;

    // A write can lose its response or conflict with a concurrent write. Re-read by reference; never blindly replay it.
    public bool ShouldReconcile => StatusCode == 503 || UpstreamStatus is HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity;

    public static MaxioException InvalidResponse() => new("Maxio returned an incomplete or invalid billing response.", 502);
}

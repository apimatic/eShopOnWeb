using System;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

// Operations and wire types are intentionally limited to the checked-in Maxio OpenAPI contract.
internal sealed class MaxioClient(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
{
    public const string ClientName = "Maxio";
    public const int PageSize = 200; // components/parameters/per-page.yaml

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public async Task<MaxioSite> ReadSiteAsync(CancellationToken ct) =>
        (await GetAsync<SiteEnvelope>("readSite", "site.json", ct)).Site ?? throw BillingException.InvalidResponse();

    public Task<ProductEnvelope[]> ListProductsAsync(int page, CancellationToken ct) =>
        GetAsync<ProductEnvelope[]>("listProductsForProductFamily", FormattableString.Invariant(
            $"product_families/handle:{Uri.EscapeDataString(options.Value.ProductFamilyHandle ?? string.Empty)}/products.json?page={page}&per_page={PageSize}"), ct);

    public async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        // The spec describes exact lookup; Advanced Billing returns 404 when there is no match.
        var response = await SendAsync<CustomerEnvelope>("readCustomerByReference", HttpMethod.Get,
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", HttpStatusCode.OK, ct, allowMissing: true);
        return response is null ? null : response.Customer ?? throw BillingException.InvalidResponse();
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(NewMaxioCustomer customer, CancellationToken ct) =>
        (await SendAsync<CustomerEnvelope>("createCustomer", HttpMethod.Post, "customers.json", HttpStatusCode.OK, ct,
            body: new CreateCustomerEnvelope(customer)))?.Customer ?? throw BillingException.InvalidResponse();

    public async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken ct)
    {
        var response = await SendAsync<SubscriptionEnvelope>("findSubscription", HttpMethod.Get,
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", HttpStatusCode.OK, ct, allowMissing: true);
        return response is null ? null : response.Subscription ?? throw BillingException.InvalidResponse();
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(NewMaxioSubscription subscription, CancellationToken ct) =>
        (await SendAsync<SubscriptionEnvelope>("createSubscription", HttpMethod.Post, "subscriptions.json", HttpStatusCode.Created, ct,
            body: new CreateSubscriptionEnvelope(subscription)))?.Subscription ?? throw BillingException.InvalidResponse();

    public Task<SubscriptionEnvelope[]> ListSubscriptionsAsync(long customerId, CancellationToken ct) =>
        GetAsync<SubscriptionEnvelope[]>("listCustomerSubscriptions",
            $"customers/{customerId.ToString(CultureInfo.InvariantCulture)}/subscriptions.json", ct);

    private async Task<T> GetAsync<T>(string operation, string path, CancellationToken ct) where T : class =>
        await SendAsync<T>(operation, HttpMethod.Get, path, HttpStatusCode.OK, ct) ?? throw BillingException.InvalidResponse();

    private async Task<T?> SendAsync<T>(string operation, HttpMethod method, string path,
        HttpStatusCode expectedStatus, CancellationToken ct, bool allowMissing = false, object? body = null) where T : class
    {
        var config = options.Value;
        if (!config.TryGetBaseAddress(out var address))
            throw BillingException.Unavailable();

        // Append to the configured base path, including when the override omits a trailing slash.
        var baseUrl = address!.AbsoluteUri;
        using var request = new HttpRequestMessage(method, baseUrl + (baseUrl.EndsWith('/') ? "" : "/") + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{config.ApiKey}:x")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
            request.Content = JsonContent.Create(body, options: Json);

        try
        {
            using var response = await http.SendAsync(request, ct);
            if (allowMissing && response.StatusCode == HttpStatusCode.NotFound)
                return null;
            if (response.StatusCode == expectedStatus)
                return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw BillingException.InvalidResponse();

            // Provider messages can contain submitted personal data. Log only the operation and status.
            logger.LogWarning("Maxio {Operation} returned HTTP {Status}.", operation, (int)response.StatusCode);
            if (method == HttpMethod.Post && response.StatusCode == HttpStatusCode.UnprocessableEntity &&
                await response.Content.ReadFromJsonAsync<MaxioErrorList>(Json, ct) is { Errors.Length: > 0 })
            {
                throw BillingException.Rejected();
            }

            throw response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500
                ? BillingException.Unavailable()
                : BillingException.InvalidResponse();
        }
        catch (JsonException)
        {
            logger.LogWarning("Maxio {Operation} returned invalid JSON.", operation);
            throw BillingException.InvalidResponse();
        }
        catch (HttpRequestException)
        {
            logger.LogWarning("Maxio {Operation} failed at the HTTP transport.", operation);
            throw BillingException.Unavailable();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Maxio {Operation} timed out.", operation);
            throw BillingException.Unavailable();
        }
    }
}

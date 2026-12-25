using System;
using System.Linq;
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

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

// HTTP contract: maxio-spec/maxio/openapi.yaml. Do not retry POSTs here.
internal sealed class MaxioClient(HttpClient http, IOptions<MaxioOptions> settings, ILogger<MaxioClient> logger)
{
    private static readonly JsonSerializerOptions WireJson = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly MaxioOptions _options = settings.Value;

    public Uri ApiBaseAddress => _options.GetApiBaseAddress() ?? throw new MaxioException(503, "Subscription billing is not configured.");

    public async Task<MaxioProduct[]> ListProductsAsync(CancellationToken ct)
    {
        const string operation = "listProductsForProductFamily";
        var products = (await SendAsync<ProductResponse[]>(operation, HttpMethod.Get,
            $"product_families/handle:{Uri.EscapeDataString(_options.ProductFamilyHandle ?? "")}/products.json", ct))!;
        return products.Select(x => x?.Product ?? throw InvalidResponse(operation)).ToArray();
    }

    public async Task<MaxioSite> ReadSiteAsync(CancellationToken ct) =>
        (await SendAsync<SiteResponse>("readSite", HttpMethod.Get, "site.json", ct))!.Site
            ?? throw InvalidResponse("readSite");

    public async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        // The single-match lookup returns 404 when the reference does not exist.
        var response = await SendAsync<CustomerResponse>("readCustomerByReference", HttpMethod.Get,
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", ct, allowNotFound: true);
        return response is null ? null : ReadCustomer(response, reference, "readCustomerByReference");
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        // eShop Identity does not store personal names; Maxio requires both fields.
        var body = new CreateCustomerRequest(new("Shopper", "Account", email, reference));
        var response = await SendAsync<CustomerResponse>("createCustomer", HttpMethod.Post, "customers.json", ct, body);
        return ReadCustomer(response!, reference, "createCustomer");
    }

    public async Task<MaxioSubscription[]> ListSubscriptionsAsync(long customerId, CancellationToken ct)
    {
        const string operation = "listCustomerSubscriptions";
        var subscriptions = (await SendAsync<SubscriptionResponse[]>(operation, HttpMethod.Get,
            FormattableString.Invariant($"customers/{customerId}/subscriptions.json"), ct))!;
        return subscriptions.Select(x => x?.Subscription is { Id: > 0 } subscription &&
            (subscription.Customer is null || subscription.Customer.Id == customerId)
                ? subscription : throw InvalidResponse(operation)).ToArray();
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference,
        string paymentCollectionMethod, CancellationToken ct)
    {
        var body = new CreateSubscriptionRequest(new(planHandle, customerId, reference, paymentCollectionMethod));
        var response = await SendAsync<SubscriptionResponse>("createSubscription", HttpMethod.Post, "subscriptions.json", ct, body);
        var subscription = response!.Subscription;
        return subscription is { Id: > 0, Product: not null } && subscription.Reference == reference
            && subscription.Customer?.Id == customerId && subscription.Product.Handle == planHandle
            ? subscription : throw InvalidResponse("createSubscription");
    }

    private MaxioCustomer ReadCustomer(CustomerResponse response, string reference, string operation) =>
        response.Customer is { Id: > 0 } customer && customer.Reference == reference
            ? customer : throw InvalidResponse(operation);

    private async Task<T?> SendAsync<T>(string operation, HttpMethod method, string path, CancellationToken ct,
        object? body = null, bool allowNotFound = false) where T : class
    {
        // Treat an override's entire path as the API prefix, with or without a trailing slash.
        var baseUrl = ApiBaseAddress.AbsoluteUri;
        var address = (baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/") + path;
        using var request = new HttpRequestMessage(method, address);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ApiKey}:x")));
        if (body is not null)
            request.Content = JsonContent.Create(body, options: WireJson);

        try
        {
            using var response = await http.SendAsync(request, ct);
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
                return null;

            if (!response.IsSuccessStatusCode)
            {
                // Never forward Maxio's validation/error bodies, which may contain customer data.
                logger.LogWarning("Maxio {Operation} returned HTTP {StatusCode}.", operation, (int)response.StatusCode);
                throw response.StatusCode switch
                {
                    HttpStatusCode.UnprocessableEntity when method == HttpMethod.Post =>
                        new MaxioException(422, "Maxio did not accept the billing request."),
                    HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout =>
                        new MaxioException(503, "Maxio is temporarily unavailable."),
                    _ => new MaxioException(502, "Maxio did not return a successful billing response.")
                };
            }

            return await response.Content.ReadFromJsonAsync<T>(WireJson, ct) ?? throw InvalidResponse(operation);
        }
        catch (HttpRequestException)
        {
            logger.LogWarning("Could not reach Maxio for {Operation}.", operation);
            throw new MaxioException(503, "Maxio is temporarily unavailable.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Maxio {Operation} timed out.", operation);
            throw new MaxioException(503, "Maxio is temporarily unavailable.");
        }
        catch (JsonException)
        {
            throw InvalidResponse(operation);
        }
    }

    private MaxioException InvalidResponse(string operation)
    {
        logger.LogWarning("Maxio returned an invalid response for {Operation}.", operation);
        return new MaxioException(502, "Maxio returned an invalid billing response.");
    }
}

internal sealed class MaxioException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

using System;
using System.Collections.Generic;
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

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

// Operation names below correspond to operationId values in maxio-spec/maxio/openapi.yaml.
internal sealed class MaxioClient(IHttpClientFactory factory, IOptions<MaxioOptions> options,
    ILogger<MaxioClient> logger)
{
    public const string ClientName = "Maxio";
    private const int PageSize = 200;
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private MaxioOptions Settings => options.Value;

    public Uri BaseAddress => Settings.GetBaseAddress() ?? throw new MaxioNotConfiguredException();

    public async Task<MaxioSite> GetSiteAsync(CancellationToken ct)
    {
        const string op = "readSite";
        var site = (await SendAsync<SiteResponse>(HttpMethod.Get, "site.json", op, ct))?.Site;
        return site is not null && !string.IsNullOrWhiteSpace(site.Currency) ? site : throw InvalidResponse(op);
    }

    public async Task<IReadOnlyList<MaxioProduct>> GetProductsAsync(CancellationToken ct)
    {
        var products = new List<MaxioProduct>();
        var family = Settings.ProductFamilyHandle;
        if (string.IsNullOrWhiteSpace(family)) throw new MaxioNotConfiguredException();
        for (var page = 1; ; page++)
        {
            var path = FormattableString.Invariant($"product_families/handle:{Escape(family)}/products.json?page={page}&per_page={PageSize}");
            var batch = await SendAsync<ProductResponse[]>(HttpMethod.Get, path, "listProductsForProductFamily", ct);
            if (batch is null || batch.Any(item => item?.Product is null))
                throw InvalidResponse("listProductsForProductFamily");
            products.AddRange(batch.Select(item => item.Product));
            if (batch.Length < PageSize) return products;
        }
    }

    public async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        const string op = "readCustomerByReference";
        var response = await SendAsync<CustomerResponse>(HttpMethod.Get,
            $"customers/lookup.json?reference={Escape(reference)}", op, ct, allowNotFound: true);
        return response is null ? null : CheckCustomer(response.Customer, reference, op);
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(string email, string reference, CancellationToken ct)
    {
        const string op = "createCustomer";
        // Identity has no name fields. Use placeholders rather than infer names from an email address.
        var request = new CreateCustomerRequest(new("eShop", "Shopper", email, reference));
        var response = await SendAsync<CustomerResponse>(HttpMethod.Post, "customers.json", op, ct, request);
        return CheckCustomer(response?.Customer, reference, op);
    }

    public async Task<MaxioSubscription[]> GetSubscriptionsAsync(long customerId, CancellationToken ct)
    {
        const string op = "listCustomerSubscriptions";
        var path = FormattableString.Invariant($"customers/{customerId}/subscriptions.json");
        var response = await SendAsync<SubscriptionResponse[]>(HttpMethod.Get, path, op, ct);
        if (response is null || response.Any(item => !OwnsSubscription(item?.Subscription, customerId)))
            throw InvalidResponse(op);
        return response.Select(item => item.Subscription).ToArray();
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(long customerId, string handle,
        string reference, string collectionMethod, CancellationToken ct)
    {
        const string op = "createSubscription";
        var request = new CreateSubscriptionRequest(new(customerId, handle, reference, collectionMethod));
        var response = await SendAsync<SubscriptionResponse>(HttpMethod.Post, "subscriptions.json", op, ct, request);
        var subscription = response?.Subscription;
        if (!OwnsSubscription(subscription, customerId) || subscription!.Reference != reference ||
            subscription.Product?.Handle != handle)
            throw InvalidResponse(op);
        return subscription;
    }

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, string operation, CancellationToken ct,
        object? body = null, bool allowNotFound = false) where T : class
    {
        var key = Settings.ApiKey;
        if (string.IsNullOrWhiteSpace(key)) throw new MaxioNotConfiguredException();
        using var http = factory.CreateClient(ClientName);
        http.BaseAddress = BaseAddress;
        // Preserve a path prefix supplied by the override, even without a trailing slash.
        var baseUrl = http.BaseAddress.AbsoluteUri;
        using var request = new HttpRequestMessage(method, baseUrl + (baseUrl.EndsWith('/') ? "" : "/") + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{key}:x")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null) request.Content = JsonContent.Create(body, options: Json);

        try
        {
            using var response = await http.SendAsync(request, ct);
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Maxio {Operation} returned HTTP {Status}", operation, (int)response.StatusCode);
                // Provider error bodies can contain personal data; never log or relay them.
                throw new MaxioException(response.StatusCode);
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw InvalidResponse(operation);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or NotSupportedException ||
                                   ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning("Maxio {Operation} failed ({ErrorType})", operation, ex.GetType().Name);
            throw new MaxioException();
        }
    }

    private MaxioCustomer CheckCustomer(MaxioCustomer? customer, string reference, string operation) =>
        customer is { Id: > 0 } && customer.Reference == reference ? customer : throw InvalidResponse(operation);

    private static bool OwnsSubscription(MaxioSubscription? subscription, long customerId) =>
        subscription is { Id: > 0 } && subscription.Customer?.Id == customerId &&
        !string.IsNullOrWhiteSpace(subscription.State) && !string.IsNullOrWhiteSpace(subscription.Currency);

    private MaxioException InvalidResponse(string operation)
    {
        logger.LogWarning("Maxio {Operation} returned an invalid response", operation);
        return new MaxioException();
    }

    private static string Escape(string value) => Uri.EscapeDataString(value);
}

internal sealed class MaxioException(HttpStatusCode? statusCode = null) : Exception
{
    public HttpStatusCode? StatusCode { get; } = statusCode;
}

internal sealed class MaxioNotConfiguredException : Exception;

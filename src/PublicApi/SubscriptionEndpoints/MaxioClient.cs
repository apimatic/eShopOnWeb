using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class MaxioClient(HttpClient httpClient, ILogger<MaxioClient> logger)
{
    private const int PageSize = 200;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    public string SiteAddress => httpClient.BaseAddress!.GetLeftPart(UriPartial.Path).TrimEnd('/');

    public async Task<MaxioSite> ReadSiteAsync(CancellationToken cancellationToken) =>
        (await GetAsync<MaxioSiteResponse>("readSite", "site.json", cancellationToken)).Site;

    public async Task<MaxioProductFamily?> FindFamilyAsync(string handle, CancellationToken cancellationToken) =>
        (await FindAsync<MaxioProductFamilyResponse>("readProductFamily",
            $"product_families/handle:{Uri.EscapeDataString(handle)}.json", cancellationToken))?.ProductFamily;

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(long familyId, CancellationToken cancellationToken)
    {
        var products = new List<MaxioProduct>();
        for (var page = 1; ; page++)
        {
            var path = FormattableString.Invariant($"product_families/{familyId}/products.json?page={page}&per_page={PageSize}");
            var entries = await GetAsync<MaxioProductResponse[]>("listProductsForProductFamily", path, cancellationToken);
            foreach (var entry in entries)
            {
                products.Add(entry.Product);
            }

            if (entries.Length < PageSize)
            {
                return products;
            }
        }
    }

    public async Task<MaxioProduct?> FindProductAsync(string handle, CancellationToken cancellationToken) =>
        (await FindAsync<MaxioProductResponse>("readProductByHandle",
            $"products/handle/{Uri.EscapeDataString(handle)}.json", cancellationToken))?.Product;

    public async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken) =>
        (await FindAsync<MaxioCustomerResponse>("readCustomerByReference",
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken))?.Customer;

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomer customer, CancellationToken cancellationToken) =>
        (await SendAsync<MaxioCustomerResponse>("createCustomer", HttpMethod.Post, "customers.json",
            new MaxioCreateCustomerRequest(customer), allowMissing: false, cancellationToken))!.Customer;

    public async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken) =>
        (await FindAsync<MaxioSubscriptionResponse>("findSubscription",
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken))?.Subscription;

    public async Task<MaxioSubscriptionResponse[]> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken) =>
        await GetAsync<MaxioSubscriptionResponse[]>("listCustomerSubscriptions",
            $"customers/{customerId.ToString(CultureInfo.InvariantCulture)}/subscriptions.json", cancellationToken);

    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscription subscription,
        CancellationToken cancellationToken) =>
        (await SendAsync<MaxioSubscriptionResponse>("createSubscription", HttpMethod.Post, "subscriptions.json",
            new MaxioCreateSubscriptionRequest(subscription), allowMissing: false, cancellationToken))!.Subscription;

    private async Task<T> GetAsync<T>(string operation, string path, CancellationToken cancellationToken) where T : class =>
        (await SendAsync<T>(operation, HttpMethod.Get, path, null, allowMissing: false, cancellationToken))!;

    private Task<T?> FindAsync<T>(string operation, string path, CancellationToken cancellationToken) where T : class =>
        SendAsync<T>(operation, HttpMethod.Get, path, null, allowMissing: true, cancellationToken);

    private async Task<T?> SendAsync<T>(string operation, HttpMethod method, string path, object? body,
        bool allowMissing, CancellationToken cancellationToken) where T : class
    {
        try
        {
            using var request = new HttpRequestMessage(method, $"{SiteAddress}/{path}");
            if (body is not null)
            {
                request.Content = JsonContent.Create(body, options: JsonOptions);
            }

            using var response = await httpClient.SendAsync(request, cancellationToken);
            if (response.StatusCode == (method == HttpMethod.Post ? HttpStatusCode.Created : HttpStatusCode.OK))
            {
                return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken) ?? throw new JsonException();
            }

            if (allowMissing && response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            logger.LogWarning("Maxio operation {Operation} returned HTTP {StatusCode}.", operation, (int)response.StatusCode);
            if (method == HttpMethod.Post && response.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                // Parse the documented 422 schemas without logging their customer or payment details.
                var errorCount = operation == "createCustomer"
                    ? await ReadCustomerErrorCountAsync(response.Content, cancellationToken)
                    : (await response.Content.ReadFromJsonAsync<MaxioErrorList>(JsonOptions, cancellationToken))?.Errors?.Length ?? 0;
                if (errorCount > 0)
                {
                    throw new BillingException(422, "Maxio rejected the billing details for this subscription.");
                }
            }

            if (response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500)
            {
                throw new BillingException(503, "Maxio is temporarily unavailable.");
            }

            throw new BillingException(502, "Maxio returned an unexpected billing response.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Maxio operation {Operation} timed out.", operation);
            throw new BillingException(503, "Maxio did not respond in time.");
        }
        catch (HttpRequestException)
        {
            logger.LogWarning("Maxio operation {Operation} could not connect.", operation);
            throw new BillingException(503, "Maxio is temporarily unavailable.");
        }
        catch (JsonException)
        {
            logger.LogWarning("Maxio operation {Operation} returned invalid JSON.", operation);
            throw new BillingException(502, "Maxio returned an invalid billing response.");
        }
    }

    private static async Task<int> ReadCustomerErrorCountAsync(HttpContent content, CancellationToken cancellationToken)
    {
        var errors = (await content.ReadFromJsonAsync<MaxioCustomerError>(JsonOptions, cancellationToken))?.Errors ?? default;
        return errors.ValueKind switch
        {
            JsonValueKind.Array => errors.GetArrayLength(),
            JsonValueKind.Object => errors.EnumerateObject().MoveNext() ? 1 : 0,
            _ => 0
        };
    }
}

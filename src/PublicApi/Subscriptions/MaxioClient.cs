using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class MaxioClient(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
{
    private static readonly JsonSerializerOptions WireJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    internal async Task<MaxioSite> ReadSiteAsync(CancellationToken ct) =>
        (await GetAsync<MaxioSiteResponse>("site.json", "readSite", ct))?.Site
        ?? throw MaxioException.InvalidResponse();

    internal async IAsyncEnumerable<MaxioProduct> ListFamilyProductsAsync(
        [EnumeratorCancellation] CancellationToken ct)
    {
        var handle = options.Value.ProductFamilyHandle;
        if (string.IsNullOrWhiteSpace(handle))
        {
            throw ConfigurationError();
        }

        var familyPath = $"product_families/handle:{Uri.EscapeDataString(handle)}";
        var family = (await GetAsync<MaxioProductFamilyResponse>($"{familyPath}.json", "readProductFamily", ct))?.ProductFamily;
        if (family?.Handle != handle)
        {
            throw MaxioException.InvalidResponse();
        }

        if (family.ArchivedAt is not null)
        {
            yield break;
        }

        const int pageSize = 200;
        for (var page = 1; ; page++)
        {
            var query = FormattableString.Invariant($"page={page}&per_page={pageSize}&include_archived=false");
            var products = await GetAsync<MaxioProductResponse[]>(
                $"{familyPath}/products.json?{query}", "listProductsForProductFamily", ct);
            foreach (var item in products ?? throw MaxioException.InvalidResponse())
            {
                yield return item?.Product ?? throw MaxioException.InvalidResponse();
            }

            if (products.Length < pageSize)
            {
                yield break;
            }
        }
    }

    internal async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var result = await GetAsync<MaxioCustomerResponse>($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}",
            "readCustomerByReference", ct, allowNotFound: true);
        return result is null ? null : result.Customer ?? throw MaxioException.InvalidResponse();
    }

    internal async Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomer customer, CancellationToken ct) =>
        (await SendAsync<MaxioCustomerResponse>(HttpMethod.Post, "customers.json", "createCustomer", ct,
            body: JsonContent.Create(new MaxioCreateCustomerRequest(customer), options: WireJson)))?.Customer
        ?? throw MaxioException.InvalidResponse();

    internal async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken ct)
    {
        var result = await GetAsync<MaxioSubscriptionResponse>($"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}",
            "findSubscription", ct, allowNotFound: true);
        return result is null ? null : result.Subscription ?? throw MaxioException.InvalidResponse();
    }

    internal async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscription subscription, CancellationToken ct) =>
        (await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Post, "subscriptions.json", "createSubscription", ct,
            body: JsonContent.Create(new MaxioCreateSubscriptionRequest(subscription), options: WireJson)))?.Subscription
        ?? throw MaxioException.InvalidResponse();

    internal async Task<MaxioSubscriptionResponse[]> ListCustomerSubscriptionsAsync(long customerId, CancellationToken ct) =>
        await GetAsync<MaxioSubscriptionResponse[]>(
            $"customers/{customerId.ToString(CultureInfo.InvariantCulture)}/subscriptions.json", "listCustomerSubscriptions", ct)
        ?? throw MaxioException.InvalidResponse();

    private Task<T?> GetAsync<T>(string path, string operation, CancellationToken ct, bool allowNotFound = false) where T : class =>
        SendAsync<T>(HttpMethod.Get, path, operation, ct, allowNotFound);

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, string operation, CancellationToken ct,
        bool allowNotFound = false, HttpContent? body = null) where T : class
    {
        using var request = new HttpRequestMessage(method, GetRequestUri(path)) { Content = body };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.Value.ApiKey}:x")));

        try
        {
            using var response = await http.SendAsync(request, ct);
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Maxio operation {Operation} returned HTTP {StatusCode}.", operation, (int)response.StatusCode);
                if (method == HttpMethod.Post && response.StatusCode == HttpStatusCode.UnprocessableEntity)
                {
                    var validation = await response.Content.ReadFromJsonAsync<MaxioValidationResponse>(WireJson, ct);
                    if (validation?.Errors.ValueKind is JsonValueKind.Array ||
                        (operation == "createCustomer" && validation?.Errors.ValueKind is JsonValueKind.Object))
                    {
                        throw new MaxioException(StatusCodes.Status422UnprocessableEntity,
                            "The billing provider could not accept the enrollment details.", canReconcile: true);
                    }
                }

                if (response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500)
                {
                    throw MaxioException.Unavailable();
                }

                throw MaxioException.InvalidResponse();
            }

            return await response.Content.ReadFromJsonAsync<T>(WireJson, ct) ?? throw MaxioException.InvalidResponse();
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            logger.LogWarning("Maxio operation {Operation} could not reach the billing provider.", operation);
            throw MaxioException.Unavailable();
        }
        catch (JsonException)
        {
            logger.LogWarning("Maxio operation {Operation} returned an unreadable JSON response.", operation);
            throw MaxioException.InvalidResponse();
        }
    }

    private Uri GetRequestUri(string path)
    {
        var settings = options.Value;
        var address = settings.BaseUrl;
        if (string.IsNullOrWhiteSpace(address) && !string.IsNullOrWhiteSpace(settings.Subdomain) &&
            Uri.CheckHostName(settings.Subdomain) == UriHostNameType.Dns && !settings.Subdomain.Contains('.'))
        {
            address = $"https://{settings.Subdomain}.chargify.com";
        }

        if (string.IsNullOrWhiteSpace(settings.ApiKey) || !Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
        {
            throw ConfigurationError();
        }

        return new Uri($"{uri.AbsoluteUri.TrimEnd('/')}/{path}");
    }

    private static MaxioException ConfigurationError() => new(
        StatusCodes.Status503ServiceUnavailable, "Subscription billing is not configured.");
}

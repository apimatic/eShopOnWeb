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
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class MaxioClient(HttpClient http, IOptions<MaxioOptions> options)
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private const int PageSize = 100;

    public async Task<MaxioSite> GetSiteAsync(CancellationToken ct) =>
        (await GetAsync<SiteResult>("site.json", ct))?.Site ?? throw InvalidResponse();

    public async Task<MaxioProductFamily> GetFamilyAsync(string handle, CancellationToken ct) =>
        (await GetAsync<ProductFamilyResult>($"product_families/handle:{Uri.EscapeDataString(handle)}.json", ct))?.ProductFamily
            ?? throw InvalidResponse();

    public Task<List<MaxioProduct>> GetProductsAsync(int familyId, CancellationToken ct) =>
        GetPagesAsync<ProductResult, MaxioProduct>($"product_families/{familyId}/products.json?include_archived=false",
            row => row.Product, ct);

    public async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var result = await GetAsync<CustomerResult>($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", ct, allowNotFound: true);
        return result is null ? null : result.Customer ?? throw InvalidResponse();
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(string reference, string email, CancellationToken ct) =>
        (await SendAsync<CustomerResult>(HttpMethod.Post, "customers.json", ct,
            new CreateCustomerRequest(new(reference, email, "eShop", "Shopper"))))?.Customer ?? throw InvalidResponse();

    public async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken ct)
    {
        var result = await GetAsync<SubscriptionResult>($"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", ct, allowNotFound: true);
        if (result is null)
            return null;
        if (result.Subscription?.Reference != reference)
            throw InvalidResponse();
        return result.Subscription;
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(int customerId, int productId, string reference,
        string collectionMethod, string token, CancellationToken ct) =>
        (await SendAsync<SubscriptionResult>(HttpMethod.Post, "subscriptions.json", ct,
            new CreateSubscriptionRequest(token, new(customerId, productId, reference, collectionMethod))))?.Subscription ?? throw InvalidResponse();

    public Task<List<MaxioSubscription>> GetSubscriptionsAsync(int customerId, CancellationToken ct) =>
        GetPagesAsync<SubscriptionResult, MaxioSubscription>($"subscriptions.json?customer_id={customerId}", row => row.Subscription, ct);

    private async Task<List<TItem>> GetPagesAsync<TRow, TItem>(string path, Func<TRow, TItem> unwrap, CancellationToken ct)
        where TItem : class where TRow : class
    {
        var items = new List<TItem>();
        for (var page = 1; ; page++)
        {
            var rows = await GetAsync<List<TRow>>($"{path}&page={page}&per_page={PageSize}", ct) ?? throw InvalidResponse();
            foreach (var row in rows)
                items.Add(row == null ? throw InvalidResponse() : unwrap(row) ?? throw InvalidResponse());
            if (rows.Count < PageSize)
                return items;
        }
    }

    private Task<T?> GetAsync<T>(string path, CancellationToken ct, bool allowNotFound = false) where T : class =>
        SendAsync<T>(HttpMethod.Get, path, ct, allowNotFound: allowNotFound);

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, CancellationToken ct, object? body = null,
        bool allowNotFound = false) where T : class
    {
        if (http.BaseAddress is not { } address)
            throw new BillingException(503, "Subscription billing is not configured.");

        // Keep a configured path prefix, even when BaseUrl has no trailing slash.
        var prefix = address.AbsoluteUri;
        using var request = new HttpRequestMessage(method, prefix + (prefix.EndsWith('/') ? "" : "/") + path);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes(options.Value.ApiKey + ":X")));
        if (body is not null)
            request.Content = JsonContent.Create(body, options: Json);

        try
        {
            using var response = await http.SendAsync(request, ct);
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
                return null;
            if (!response.IsSuccessStatusCode)
                throw new MaxioException(response.StatusCode,
                    response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500);

            return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw InvalidResponse();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new MaxioException(null, unavailable: true);
        }
        catch (HttpRequestException)
        {
            throw new MaxioException(null, unavailable: true);
        }
        catch (JsonException)
        {
            throw InvalidResponse();
        }
    }

    public static MaxioException InvalidResponse() => new(null);
}

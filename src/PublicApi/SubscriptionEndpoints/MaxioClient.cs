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

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class MaxioClient(HttpClient http, IOptions<MaxioOptions> options)
{
    private const int PageSize = 200; // components/parameters/per-page.yaml
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly MaxioOptions _options = options.Value;

    public async Task<MaxioSite> ReadSiteAsync(CancellationToken ct) =>
        (await SendAsync<SiteResponse>(HttpMethod.Get, "site.json", ct)).Site ?? throw MaxioException.BadResponse();

    public async Task<IReadOnlyList<MaxioProduct>> ListFamilyProductsAsync(CancellationToken ct)
    {
        var family = Uri.EscapeDataString(_options.ProductFamilyHandle ?? string.Empty);
        var products = new List<MaxioProduct>();
        for (var page = 1; ; page++)
        {
            var path = FormattableString.Invariant($"product_families/handle:{family}/products.json?page={page}&per_page={PageSize}");
            var items = await SendAsync<ProductResponse[]>(HttpMethod.Get, path, ct);
            foreach (var item in items)
            {
                products.Add(item?.Product ?? throw MaxioException.BadResponse());
            }

            if (items.Length < PageSize)
            {
                return products;
            }
        }
    }

    public async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var response = await FindAsync<CustomerResponse>($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", ct);
        return response is null ? null : response.Customer ?? throw MaxioException.BadResponse();
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(NewCustomer customer, CancellationToken ct) =>
        (await SendAsync<CustomerResponse>(HttpMethod.Post, "customers.json", ct, new CreateCustomerRequest(customer))).Customer
        ?? throw MaxioException.BadResponse();

    public async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken ct)
    {
        var response = await FindAsync<SubscriptionResponse>($"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", ct);
        return response is null ? null : response.Subscription ?? throw MaxioException.BadResponse();
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(NewSubscription subscription, CancellationToken ct) =>
        (await SendAsync<SubscriptionResponse>(HttpMethod.Post, "subscriptions.json", ct, new CreateSubscriptionRequest(subscription))).Subscription
        ?? throw MaxioException.BadResponse();

    public Task<SubscriptionResponse[]> ListCustomerSubscriptionsAsync(long customerId, CancellationToken ct) =>
        SendAsync<SubscriptionResponse[]>(HttpMethod.Get, FormattableString.Invariant($"customers/{customerId}/subscriptions.json"), ct);

    private async Task<T?> FindAsync<T>(string path, CancellationToken ct)
    {
        try
        {
            return await SendAsync<T>(HttpMethod.Get, path, ct);
        }
        catch (MaxioException ex) when (ex.UpstreamStatus == HttpStatusCode.NotFound)
        {
            return default;
        }
    }

    private async Task<T> SendAsync<T>(HttpMethod method, string path, CancellationToken ct, object? body = null)
    {
        if (!_options.TryGetBaseUrl(out var baseUrl))
        {
            throw MaxioException.NotConfigured();
        }

        // Preserve a configured base path (including when the override has no trailing slash).
        var url = baseUrl.EndsWith('/') ? baseUrl + path : $"{baseUrl}/{path}";
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ApiKey}:x")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: Json);
        }

        try
        {
            using var response = await http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                // Do not surface upstream error bodies: validation details can contain customer data.
                throw new MaxioException(response.StatusCode);
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw MaxioException.BadResponse();
        }
        catch (HttpRequestException)
        {
            throw MaxioException.Unavailable();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw MaxioException.Unavailable();
        }
        catch (JsonException)
        {
            throw MaxioException.BadResponse();
        }
    }
}

internal sealed class MaxioException(HttpStatusCode? upstreamStatus, bool temporary = false) : Exception
{
    public HttpStatusCode? UpstreamStatus { get; } = upstreamStatus;
    public bool IsUnavailable { get; } = temporary || upstreamStatus is HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError;

    public static MaxioException NotConfigured() => new(null, temporary: true);
    public static MaxioException Unavailable() => new(null, temporary: true);
    public static MaxioException BadResponse() => new(null);
}

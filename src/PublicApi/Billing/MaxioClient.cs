using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed class MaxioClient(HttpClient http, IOptions<MaxioOptions> options)
{
    private const int PageSize = 200;
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    private MaxioOptions Settings => options.Value;
    public Uri? BaseAddress => Settings.GetBaseAddress();
    public bool IsConfigured => BaseAddress is not null && !string.IsNullOrWhiteSpace(Settings.ApiKey) &&
        !string.IsNullOrWhiteSpace(Settings.ProductFamilyHandle);

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(CancellationToken ct)
    {
        var family = Uri.EscapeDataString(Settings.ProductFamilyHandle!);
        var products = new List<MaxioProduct>();
        for (var page = 1; page <= 100; page++)
        {
            var path = FormattableString.Invariant($"product_families/handle:{family}/products.json?page={page}&per_page={PageSize}&include_archived=false");
            var result = await SendAsync<ProductEnvelope[]>("list products", HttpMethod.Get, path, HttpStatusCode.OK, ct);
            foreach (var item in result)
            {
                products.Add(item?.Product ?? throw new MaxioException("list products"));
            }

            if (result.Length < PageSize)
            {
                return products;
            }
        }

        throw new MaxioException("list products (pagination limit)");
    }

    public Task<SiteEnvelope> GetSiteAsync(CancellationToken ct) =>
        SendAsync<SiteEnvelope>("read site", HttpMethod.Get, "site.json", HttpStatusCode.OK, ct);

    public Task<CustomerEnvelope?> FindCustomerAsync(string reference, CancellationToken ct) =>
        // The documented lookup returns 200 on a match; the sandbox returns 404 on a miss.
        LookupAsync<CustomerEnvelope>("read customer", $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", ct);

    public Task<CustomerEnvelope> CreateCustomerAsync(NewCustomer customer, CancellationToken ct) =>
        SendAsync<CustomerEnvelope>("create customer", HttpMethod.Post, "customers.json", HttpStatusCode.OK, ct,
            new CreateCustomerRequest(customer));

    public Task<SubscriptionEnvelope?> FindSubscriptionAsync(string reference, CancellationToken ct) =>
        LookupAsync<SubscriptionEnvelope>("read subscription", $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", ct);

    public Task<SubscriptionEnvelope> CreateSubscriptionAsync(NewSubscription subscription, CancellationToken ct) =>
        SendAsync<SubscriptionEnvelope>("create subscription", HttpMethod.Post, "subscriptions.json", HttpStatusCode.Created, ct,
            new CreateSubscriptionRequest(subscription));

    public Task<SubscriptionEnvelope[]> ListCustomerSubscriptionsAsync(long customerId, CancellationToken ct) =>
        SendAsync<SubscriptionEnvelope[]>("list customer subscriptions", HttpMethod.Get,
            $"customers/{customerId.ToString(CultureInfo.InvariantCulture)}/subscriptions.json", HttpStatusCode.OK, ct);

    private async Task<T?> LookupAsync<T>(string operation, string path, CancellationToken ct) where T : class
    {
        try
        {
            return await SendAsync<T>(operation, HttpMethod.Get, path, HttpStatusCode.OK, ct);
        }
        catch (MaxioException ex) when (ex.Status == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<T> SendAsync<T>(string operation, HttpMethod method, string path, HttpStatusCode expected,
        CancellationToken ct, object? body = null) where T : class
    {
        // Append to the configured base path (even when the override has no trailing slash).
        var baseUrl = BaseAddress!.OriginalString;
        using var request = new HttpRequestMessage(method, baseUrl + (baseUrl.EndsWith('/') ? "" : "/") + path);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var credential = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Settings.ApiKey}:x"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credential);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType(), options: Json);
        }

        try
        {
            using var response = await http.SendAsync(request, ct);
            if (response.StatusCode != expected)
            {
                // Provider validation bodies can contain customer data. Never pass them through.
                throw new MaxioException(operation, response.StatusCode);
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw new MaxioException(operation);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or NotSupportedException ||
                                   ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw new MaxioException(operation);
        }
    }
}

internal sealed class MaxioException(string operation, HttpStatusCode? status = null) : Exception("Maxio request failed.")
{
    public string Operation { get; } = operation;
    public HttpStatusCode? Status { get; } = status;
}

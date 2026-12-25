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
    private const int PageSize = 200;
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(CancellationToken ct)
    {
        var products = new List<MaxioProduct>();
        for (var page = 1; ; page++)
        {
            var batch = (await SendAsync<MaxioProductEnvelope[]>(HttpMethod.Get,
                $"products.json?include_archived=false&page={page}&per_page={PageSize}", ct))!;
            foreach (var entry in batch)
                products.Add(entry?.Product ?? throw MaxioException.InvalidResponse());
            if (batch.Length < PageSize) return products;
        }
    }

    public async Task<MaxioSite> ReadSiteAsync(CancellationToken ct) =>
        (await SendAsync<MaxioSiteEnvelope>(HttpMethod.Get, "site.json", ct))?.Site
        ?? throw MaxioException.InvalidResponse();

    public async Task<MaxioProduct?> ReadProductAsync(string handle, CancellationToken ct) =>
        await FindAsync<MaxioProductEnvelope, MaxioProduct>($"products/handle/{Uri.EscapeDataString(handle)}.json", x => x.Product, ct);

    public async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken ct) =>
        await FindAsync<MaxioCustomerEnvelope, MaxioCustomer>($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", x => x.Customer, ct);

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomer customer, CancellationToken ct) =>
        (await SendAsync<MaxioCustomerEnvelope>(HttpMethod.Post, "customers.json", ct, new MaxioCreateCustomerEnvelope(customer)))?.Customer
        ?? throw MaxioException.InvalidResponse();

    public async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken ct) =>
        await FindAsync<MaxioSubscriptionEnvelope, MaxioSubscription>($"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", x => x.Subscription, ct);

    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscription subscription, CancellationToken ct) =>
        (await SendAsync<MaxioSubscriptionEnvelope>(HttpMethod.Post, "subscriptions.json", ct, new MaxioCreateSubscriptionEnvelope(subscription)))?.Subscription
        ?? throw MaxioException.InvalidResponse();

    public async Task<MaxioSubscriptionEnvelope[]> ListCustomerSubscriptionsAsync(long customerId, CancellationToken ct) =>
        (await SendAsync<MaxioSubscriptionEnvelope[]>(HttpMethod.Get, $"customers/{customerId}/subscriptions.json", ct))!;

    private async Task<T?> FindAsync<TEnvelope, T>(string path, Func<TEnvelope, T?> unwrap, CancellationToken ct)
        where TEnvelope : class where T : class
    {
        var envelope = await SendAsync<TEnvelope>(HttpMethod.Get, path, ct, allowNotFound: true);
        return envelope is null ? null : unwrap(envelope) ?? throw MaxioException.InvalidResponse();
    }

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, CancellationToken ct,
        object? body = null, bool allowNotFound = false) where T : class
    {
        var settings = options.Value;
        if (http.BaseAddress is null || string.IsNullOrWhiteSpace(settings.ApiKey) ||
            string.IsNullOrWhiteSpace(settings.ProductFamilyHandle))
            throw new MaxioException("Billing configuration is missing or invalid.", retryable: true);

        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{settings.ApiKey}:x")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null) request.Content = JsonContent.Create(body, options: Json);

        try
        {
            using var response = await http.SendAsync(request, ct);
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode)
            {
                throw new MaxioException("Billing provider returned an error.", response.StatusCode,
                    response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500);
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw MaxioException.InvalidResponse();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new MaxioException("Billing provider timed out.", retryable: true);
        }
        catch (HttpRequestException)
        {
            throw new MaxioException("Billing provider is unreachable.", retryable: true);
        }
        catch (JsonException)
        {
            throw MaxioException.InvalidResponse();
        }
    }
}

internal sealed class MaxioException(string message, HttpStatusCode? upstreamStatus = null, bool retryable = false)
    : Exception(message)
{
    public HttpStatusCode? UpstreamStatus { get; } = upstreamStatus;
    public bool Retryable { get; } = retryable;

    public static MaxioException InvalidResponse() => new("Billing provider returned an unexpected response.");
}

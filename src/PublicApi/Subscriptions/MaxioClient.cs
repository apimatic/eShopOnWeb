using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class MaxioClient(HttpClient http, IOptions<MaxioOptions> options)
{
    private const int PageSize = 200;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    public string? ProductFamilyHandle => options.Value.ProductFamilyHandle;

    public async Task<MaxioSite> ReadSiteAsync(CancellationToken ct) =>
        Require((await SendAsync<MaxioSiteEnvelope>("readSite", "site.json", ct)).Site);

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(CancellationToken ct)
    {
        var products = new List<MaxioProduct>();
        var family = Uri.EscapeDataString(ProductFamilyHandle ?? "");
        for (var page = 1; ; page++)
        {
            var path = FormattableString.Invariant($"product_families/handle:{family}/products.json?page={page}&per_page={PageSize}");
            var result = await SendAsync<MaxioProductEnvelope[]>("listProductsForProductFamily", path, ct);
            foreach (var entry in result)
                products.Add(Require(entry?.Product));

            if (result.Length < PageSize)
                return products;
        }
    }

    public async Task<MaxioProduct?> FindProductAsync(string handle, CancellationToken ct) =>
        await GetOrNotFoundAsync<MaxioProductEnvelope>("readProductByHandle",
            $"products/handle/{Uri.EscapeDataString(handle)}.json", ct) is { } result ? Require(result.Product) : null;

    public async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken ct) =>
        await GetOrNotFoundAsync<MaxioCustomerEnvelope>("readCustomerByReference",
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", ct) is { } result ? Require(result.Customer) : null;

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomer customer, CancellationToken ct) =>
        Require((await SendAsync<MaxioCustomerEnvelope>("createCustomer", "customers.json", ct,
            new MaxioCreateCustomerEnvelope(customer))).Customer);

    public async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken ct) =>
        await GetOrNotFoundAsync<MaxioSubscriptionEnvelope>("findSubscription",
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", ct) is { } result ? Require(result.Subscription) : null;

    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscription subscription, CancellationToken ct) =>
        Require((await SendAsync<MaxioSubscriptionEnvelope>("createSubscription", "subscriptions.json", ct,
            new MaxioCreateSubscriptionEnvelope(subscription))).Subscription);

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken ct)
    {
        var path = $"customers/{customerId.ToString(CultureInfo.InvariantCulture)}/subscriptions.json";
        var result = await SendAsync<MaxioSubscriptionEnvelope[]>("listCustomerSubscriptions", path, ct);
        return Array.ConvertAll(result, entry => Require(entry?.Subscription));
    }

    private async Task<T?> GetOrNotFoundAsync<T>(string operation, string path, CancellationToken ct) where T : class
    {
        try { return await SendAsync<T>(operation, path, ct); }
        catch (MaxioException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    private async Task<T> SendAsync<T>(string operation, string path, CancellationToken ct, object? body = null)
        where T : class
    {
        if (http.BaseAddress is null || string.IsNullOrWhiteSpace(options.Value.ApiKey)
            || string.IsNullOrWhiteSpace(options.Value.ProductFamilyHandle))
            throw new MaxioException(operation, MaxioFailure.Configuration);

        // Keep an override's path prefix whether or not it ends in a slash. The override never gets a site suffix.
        var address = new Uri(http.BaseAddress.AbsoluteUri.TrimEnd('/') + "/" + path);
        using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, address);
        if (body is not null)
            request.Content = JsonContent.Create(body, options: Json);

        try
        {
            using var response = await http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
                throw new MaxioException(operation, MaxioFailure.Http, response.StatusCode);

            return await response.Content.ReadFromJsonAsync<T>(Json, ct)
                ?? throw new MaxioException(operation, MaxioFailure.InvalidResponse);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new MaxioException(operation, MaxioFailure.Timeout);
        }
        catch (HttpRequestException)
        {
            throw new MaxioException(operation, MaxioFailure.Transport);
        }
        catch (JsonException)
        {
            throw new MaxioException(operation, MaxioFailure.InvalidResponse);
        }
    }

    internal static T Require<T>(T? value) where T : class =>
        value ?? throw new MaxioException("response validation", MaxioFailure.InvalidResponse);
}

internal enum MaxioFailure { Configuration, Http, Timeout, Transport, InvalidResponse }

internal sealed class MaxioException(string operation, MaxioFailure failure, HttpStatusCode? statusCode = null)
    : Exception("The billing provider request could not be completed.")
{
    public string Operation { get; } = operation;
    public MaxioFailure Failure { get; } = failure;
    public HttpStatusCode? StatusCode { get; } = statusCode;

    // The remote write may have committed despite the failure. Never automatically resend it.
    public bool MayHaveCommitted => Failure is MaxioFailure.Transport or MaxioFailure.Timeout or MaxioFailure.InvalidResponse
        || StatusCode is >= HttpStatusCode.InternalServerError;
}

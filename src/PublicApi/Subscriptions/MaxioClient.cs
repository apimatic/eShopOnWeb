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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioClient(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
{
    private const int PageSize = 200;
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    internal async Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken)
    {
        var site = (await GetAsync<SiteEnvelope>("site.json", cancellationToken)).Site;
        return site is { Id: > 0 } && !string.IsNullOrWhiteSpace(site.Currency)
            ? site : throw MaxioException.InvalidResponse();
    }

    internal async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(CancellationToken cancellationToken)
    {
        var handle = options.Value.ProductFamilyHandle;
        if (string.IsNullOrWhiteSpace(handle))
        {
            throw MaxioException.Configuration();
        }

        var products = new List<MaxioProduct>();
        for (var page = 1; ; page++)
        {
            var path = FormattableString.Invariant($"product_families/handle:{Uri.EscapeDataString(handle)}/products.json?page={page}&per_page={PageSize}");
            var batch = await GetAsync<ProductEnvelope[]>(path, cancellationToken);
            foreach (var item in batch)
            {
                products.Add(item?.Product ?? throw MaxioException.InvalidResponse());
            }

            if (batch.Length < PageSize)
            {
                return products;
            }
        }
    }

    internal async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get,
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        var customer = (await ReadAsync<CustomerEnvelope>(response, cancellationToken)).Customer;
        return customer is { Id: > 0 } && customer.Reference == reference
            ? customer : throw MaxioException.InvalidResponse();
    }

    internal async Task<MaxioCustomer> CreateCustomerAsync(CreateCustomer customer, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Post, "customers.json",
            JsonContent.Create(new CreateCustomerEnvelope(customer), options: Json), cancellationToken);
        if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            // Maxio enforces unique customer references across concurrent requests.
            return await FindCustomerAsync(customer.Reference, cancellationToken) ?? throw MaxioException.InvalidResponse();
        }

        var created = (await ReadAsync<CustomerEnvelope>(response, cancellationToken)).Customer;
        return created is { Id: > 0 } && created.Reference == customer.Reference
            ? created : throw MaxioException.InvalidResponse();
    }

    internal async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get,
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", null, cancellationToken);
        return response.StatusCode == HttpStatusCode.NotFound
            ? null : Unwrap(await ReadAsync<SubscriptionEnvelope>(response, cancellationToken));
    }

    internal async Task<MaxioSubscription[]> ListSubscriptionsAsync(int customerId, CancellationToken cancellationToken)
    {
        var path = $"customers/{customerId.ToString(CultureInfo.InvariantCulture)}/subscriptions.json";
        var response = await GetAsync<SubscriptionEnvelope[]>(path, cancellationToken);
        return Array.ConvertAll(response, Unwrap);
    }

    internal async Task<MaxioSubscription?> CreateSubscriptionAsync(CreateSubscription subscription, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Post, "subscriptions.json",
            JsonContent.Create(new CreateSubscriptionEnvelope(subscription), options: Json), cancellationToken);
        if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            // Only the documented validation error permits another attempt. Other failures may have committed.
            var rejection = await ReadJsonAsync<SubscriptionErrorResponse>(response, cancellationToken);
            if (rejection.Errors is { Length: > 0 } && string.IsNullOrEmpty(rejection.ActionLink))
            {
                return null;
            }

            throw MaxioException.InvalidResponse();
        }

        return Unwrap(await ReadAsync<SubscriptionEnvelope>(response, cancellationToken));
    }

    private static MaxioSubscription Unwrap(SubscriptionEnvelope? envelope) =>
        envelope?.Subscription is { Id: > 0 } subscription && !string.IsNullOrWhiteSpace(subscription.State)
            ? subscription : throw MaxioException.InvalidResponse();

    private async Task<T> GetAsync<T>(string path, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get, path, null, cancellationToken);
        return await ReadAsync<T>(response, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? content,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, (Uri?)null) { Content = content };
        var settings = options.Value;
        if (string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            throw MaxioException.Configuration();
        }

        var baseAddress = settings.GetBaseAddress().AbsoluteUri;
        request.RequestUri = new Uri($"{baseAddress.TrimEnd('/')}/{path}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.ASCII.GetBytes($"{settings.ApiKey}:x")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        try
        {
            return await http.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException)
        {
            logger.LogWarning("Maxio could not be reached.");
            throw MaxioException.Unavailable();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("A Maxio request timed out.");
            throw MaxioException.Unavailable();
        }
    }

    private async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode)
        {
            logger.LogWarning("Maxio returned HTTP {StatusCode}.", (int)response.StatusCode);
            throw (int)response.StatusCode >= 500 || response.StatusCode == HttpStatusCode.TooManyRequests
                ? MaxioException.Unavailable() : MaxioException.InvalidResponse();
        }

        return await ReadJsonAsync<T>(response, cancellationToken);
    }

    private static async Task<T> ReadJsonAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken)
                ?? throw MaxioException.InvalidResponse();
        }
        catch (JsonException)
        {
            throw MaxioException.InvalidResponse();
        }
    }
}

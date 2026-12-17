using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioApiClient : IMaxioApiClient
{
    private const int PageSize = 200;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;

    public MaxioApiClient(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(
        CancellationToken cancellationToken = default)
    {
        var products = new List<MaxioProduct>();
        var page = 1;

        while (true)
        {
            var path = $"products.json?page={page}&per_page={PageSize}";
            var items = await GetAsync<List<MaxioProductResponse>>(path, cancellationToken)
                .ConfigureAwait(false);

            if (items is null || items.Count == 0)
            {
                break;
            }

            foreach (var item in items)
            {
                if (item.Product is not null)
                {
                    products.Add(item.Product);
                }
            }

            if (items.Count < PageSize)
            {
                break;
            }

            page++;
        }

        return products;
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(
        string reference,
        CancellationToken cancellationToken = default)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var response = await GetAsync<MaxioCustomerResponse>(
                path,
                cancellationToken,
                allowNotFound: true)
            .ConfigureAwait(false);

        return response?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(
        MaxioCreateCustomer customer,
        CancellationToken cancellationToken = default)
    {
        var request = new MaxioCreateCustomerRequest { Customer = customer };
        var response = await PostAsync<MaxioCreateCustomerRequest, MaxioCustomerResponse>(
                "customers.json",
                request,
                cancellationToken)
            .ConfigureAwait(false);

        return response?.Customer
            ?? throw new InvalidOperationException("Maxio did not return a customer in the create customer response.");
    }

    public async Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(
        string reference,
        CancellationToken cancellationToken = default)
    {
        var path = $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var response = await GetAsync<MaxioSubscriptionResponse>(
                path,
                cancellationToken,
                allowNotFound: true)
            .ConfigureAwait(false);

        return response?.Subscription;
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(
        MaxioCreateSubscription subscription,
        CancellationToken cancellationToken = default)
    {
        var request = new MaxioCreateSubscriptionRequest { Subscription = subscription };
        var response = await PostAsync<MaxioCreateSubscriptionRequest, MaxioSubscriptionResponse>(
                "subscriptions.json",
                request,
                cancellationToken)
            .ConfigureAwait(false);

        return response?.Subscription
            ?? throw new InvalidOperationException("Maxio did not return a subscription in the create subscription response.");
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListSubscriptionsForCustomerAsync(
        int customerId,
        CancellationToken cancellationToken = default)
    {
        var subscriptions = new List<MaxioSubscription>();
        var page = 1;

        while (true)
        {
            var path = $"subscriptions.json?customer_id={customerId}&page={page}&per_page={PageSize}";
            var items = await GetAsync<List<MaxioSubscriptionResponse>>(path, cancellationToken)
                .ConfigureAwait(false);

            if (items is null || items.Count == 0)
            {
                break;
            }

            foreach (var item in items)
            {
                if (item.Subscription is not null)
                {
                    subscriptions.Add(item.Subscription);
                }
            }

            if (items.Count < PageSize)
            {
                break;
            }

            page++;
        }

        return subscriptions;
    }

    private async Task<T?> GetAsync<T>(
        string relativePath,
        CancellationToken cancellationToken,
        bool allowNotFound = false)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, relativePath);
        using var response = await _httpClient
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);

        if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
        {
            return default;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw await MaxioApiException.FromResponseAsync(response, cancellationToken).ConfigureAwait(false);
        }

        return await DeserializeAsync<T>(response, cancellationToken).ConfigureAwait(false);
    }

    private async Task<TResponse?> PostAsync<TRequest, TResponse>(
        string relativePath,
        TRequest payload,
        CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(payload, JsonOptions);
        using var request = new HttpRequestMessage(HttpMethod.Post, relativePath)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

        using var response = await _httpClient
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            throw await MaxioApiException.FromResponseAsync(response, cancellationToken).ConfigureAwait(false);
        }

        return await DeserializeAsync<TResponse>(response, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<T?> DeserializeAsync<T>(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        await using var stream = await response.Content
            .ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);

        if (stream.CanSeek && stream.Length == 0)
        {
            return default;
        }

        return await JsonSerializer
            .DeserializeAsync<T>(stream, JsonOptions, cancellationToken)
            .ConfigureAwait(false);
    }
}

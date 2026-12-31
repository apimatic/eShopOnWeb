using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Thin typed client over the Maxio Advanced Billing REST API. Every failure surfaces as a <see cref="BillingProviderException"/>.
/// </summary>
public class MaxioClient
{
    private const int MaxPageSize = 200;
    private const int MaxLoggedErrorLength = 500;

    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;

    public MaxioClient(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(string productFamilyHandle)
    {
        var products = new List<MaxioProduct>();
        for (var page = 1; ; page++)
        {
            var path = $"product_families/handle:{Uri.EscapeDataString(productFamilyHandle)}/products.json?page={page}&per_page={MaxPageSize}";
            var batch = await GetAsync<List<ProductEnvelope>>(path);
            products.AddRange(batch.Select(e => e.Product));

            if (batch.Count < MaxPageSize)
            {
                return products;
            }
        }
    }

    public async Task<MaxioCustomer?> FindCustomerAsync(string reference) =>
        (await FindAsync<CustomerEnvelope>($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}"))?.Customer;

    public async Task<MaxioCustomer> CreateCustomerAsync(CreateMaxioCustomer customer) =>
        (await PostAsync<CreateCustomerEnvelope, CustomerEnvelope>("customers.json", new(customer))).Customer;

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId) =>
        (await GetAsync<List<SubscriptionEnvelope>>($"customers/{customerId}/subscriptions.json"))
            .Select(e => e.Subscription)
            .ToList();

    public async Task<MaxioSubscription> ReadSubscriptionAsync(long subscriptionId) =>
        (await GetAsync<SubscriptionEnvelope>($"subscriptions/{subscriptionId}.json")).Subscription;

    public async Task<MaxioSubscription?> FindSubscriptionAsync(string reference) =>
        (await FindAsync<SubscriptionEnvelope>($"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}"))?.Subscription;

    public async Task<MaxioSubscription> CreateSubscriptionAsync(CreateMaxioSubscription subscription) =>
        (await PostAsync<CreateSubscriptionEnvelope, SubscriptionEnvelope>("subscriptions.json", new(subscription))).Subscription;

    private Task<T> GetAsync<T>(string path) => SendAsync<T>(new HttpRequestMessage(HttpMethod.Get, path));

    private async Task<T?> FindAsync<T>(string path) where T : class
    {
        try
        {
            return await GetAsync<T>(path);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private Task<TResponse> PostAsync<TRequest, TResponse>(string path, TRequest body) =>
        SendAsync<TResponse>(new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = JsonContent.Create(body, options: _jsonOptions)
        });

    private async Task<T> SendAsync<T>(HttpRequestMessage request)
    {
        // Leave the query string out of diagnostics; the path is enough to identify the call.
        var operation = $"{request.Method} {request.RequestUri!.OriginalString.Split('?')[0]}";

        using (request)
        {
            try
            {
                using var response = await _httpClient.SendAsync(request);
                if (!response.IsSuccessStatusCode)
                {
                    var error = await response.Content.ReadAsStringAsync();
                    throw new MaxioApiException(response.StatusCode,
                        $"Maxio {operation} returned {(int)response.StatusCode}: {error[..Math.Min(error.Length, MaxLoggedErrorLength)]}");
                }

                return await response.Content.ReadFromJsonAsync<T>(_jsonOptions)
                    ?? throw new BillingProviderException($"Maxio {operation} returned an empty body", isTransient: false);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                throw new BillingProviderException($"Maxio {operation} got no response", isTransient: true, ex);
            }
            catch (JsonException ex)
            {
                throw new BillingProviderException($"Maxio {operation} returned an unexpected body", isTransient: false, ex);
            }
        }
    }
}

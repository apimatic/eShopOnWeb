using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// The Maxio Advanced Billing operations this app uses, as defined by maxio-spec/maxio/openapi.yaml.
/// Failures surface as <see cref="BillingRejectedException"/> (422) or <see cref="BillingUnavailableException"/> (anything else).
/// </summary>
internal class MaxioClient
{
    private const int PRODUCTS_PER_PAGE = 200; // the maximum the spec allows

    private static readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly HttpClient _httpClient;

    public MaxioClient(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    // listProductsForProductFamily; archived products are left out by default.
    public async Task<List<MaxioProduct>> ListProductsAsync(string productFamilyHandle, CancellationToken cancellationToken)
    {
        var products = new List<MaxioProduct>();

        for (var page = 1; ; page++)
        {
            var path = $"product_families/handle:{Uri.EscapeDataString(productFamilyHandle)}/products.json?page={page}&per_page={PRODUCTS_PER_PAGE}";
            var items = await GetAsync<List<ProductResponse>>("listProductsForProductFamily", path, cancellationToken)
                ?? throw new BillingUnavailableException($"Maxio has no product family with handle '{productFamilyHandle}'.");

            products.AddRange(items.Select(item => item.Product));

            if (items.Count < PRODUCTS_PER_PAGE)
            {
                return products;
            }
        }
    }

    // readSite
    public async Task<MaxioSite?> ReadSiteAsync(CancellationToken cancellationToken)
        => (await GetAsync<SiteResponse>("readSite", "site.json", cancellationToken))?.Site;

    // readCustomerByReference
    public async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
        => (await GetAsync<CustomerResponse>("readCustomerByReference", $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken))?.Customer;

    // createCustomer
    public async Task<MaxioCustomer> CreateCustomerAsync(CreateCustomer customer)
        => (await PostAsync<CreateCustomerRequest, CustomerResponse>("createCustomer", "customers.json", new(customer))).Customer;

    // listCustomerSubscriptions; the operation is not paged.
    public async Task<List<MaxioSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        var items = await GetAsync<List<SubscriptionResponse>>("listCustomerSubscriptions", $"customers/{customerId}/subscriptions.json", cancellationToken);
        return items?.Select(item => item.Subscription).ToList() ?? new List<MaxioSubscription>();
    }

    // findSubscription
    public async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken)
        => (await GetAsync<SubscriptionResponse>("findSubscription", $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken))?.Subscription;

    // createSubscription
    public async Task<MaxioSubscription> CreateSubscriptionAsync(CreateSubscription subscription)
        => (await PostAsync<CreateSubscriptionRequest, SubscriptionResponse>("createSubscription", "subscriptions.json", new(subscription))).Subscription;

    /// <returns>Null when Maxio answers 404.</returns>
    private async Task<T?> GetAsync<T>(string operation, string path, CancellationToken cancellationToken) where T : class
    {
        return await SendAsync(operation, async () =>
        {
            using var response = await _httpClient.GetAsync(path, cancellationToken);
            return response.StatusCode == HttpStatusCode.NotFound ? null : await ReadAsync<T>(operation, response, cancellationToken);
        }, cancellationToken);
    }

    // Writes are never cancelled along with the caller's request: that would leave their outcome unknown.
    private async Task<TResponse> PostAsync<TRequest, TResponse>(string operation, string path, TRequest request) where TResponse : class
    {
        return await SendAsync(operation, async () =>
        {
            using var response = await _httpClient.PostAsJsonAsync(path, request, _jsonOptions);
            return await ReadAsync<TResponse>(operation, response, CancellationToken.None);
        }, CancellationToken.None);
    }

    private static async Task<T> SendAsync<T>(string operation, Func<Task<T>> send, CancellationToken cancellationToken)
    {
        try
        {
            return await send();
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new BillingUnavailableException($"Maxio {operation} failed: {ex.Message}", ex);
        }
    }

    private static async Task<T> ReadAsync<T>(string operation, HttpResponseMessage response, CancellationToken cancellationToken) where T : class
    {
        if (response.IsSuccessStatusCode)
        {
            return await response.Content.ReadFromJsonAsync<T>(_jsonOptions, cancellationToken)
                ?? throw new BillingUnavailableException($"Maxio {operation} returned an empty response.");
        }

        var errors = GetErrors(await response.Content.ReadAsStringAsync(cancellationToken));

        if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            throw new BillingRejectedException(errors.Count > 0 ? string.Join(" ", errors) : "The billing system rejected the request.");
        }

        throw new BillingUnavailableException($"Maxio {operation} returned {(int)response.StatusCode}. {string.Join(" ", errors)}".TrimEnd());
    }

    /// <summary>
    /// Reads the spec's Error-List-Response ("errors" as a list) and Customer-Error-Response ("errors" as a list or as a map).
    /// </summary>
    private static List<string> GetErrors(string body)
    {
        var messages = new List<string>();
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("errors", out var errors))
            {
                if (errors.ValueKind == JsonValueKind.Array)
                {
                    messages.AddRange(errors.EnumerateArray().Select(error => error.ToString()));
                }
                else if (errors.ValueKind == JsonValueKind.Object)
                {
                    messages.AddRange(errors.EnumerateObject().Select(error => $"{error.Name}: {error.Value}"));
                }
            }
        }
        catch (JsonException)
        {
            // Not every failure has a JSON body; the status code has to do then.
        }

        return messages;
    }
}

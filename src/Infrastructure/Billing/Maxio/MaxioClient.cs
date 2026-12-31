using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Thin typed client over the Maxio Advanced Billing REST API, written against the OpenAPI spec in maxio-spec/.
/// Throws <see cref="MaxioValidationException"/> for 422 responses and <see cref="BillingUnavailableException"/>
/// for every other failure.
/// </summary>
internal class MaxioClient
{
    private const int MaxPageSize = 200;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;

    public MaxioClient(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    /// <summary>readSite</summary>
    public async Task<MaxioSite> ReadSiteAsync(CancellationToken cancellationToken) =>
        (await GetAsync<SiteResponse>("site.json", cancellationToken) ?? throw NotFound("site.json")).Site;

    /// <summary>listProductsForProductFamily</summary>
    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(string productFamilyHandle, CancellationToken cancellationToken)
    {
        var path = $"product_families/handle:{Uri.EscapeDataString(productFamilyHandle)}/products.json";
        var products = new List<MaxioProduct>();
        for (var page = 1; ; page++)
        {
            var batch = await GetAsync<List<ProductResponse>>($"{path}?page={page}&per_page={MaxPageSize}", cancellationToken)
                ?? throw NotFound(path);
            products.AddRange(batch.Select(item => item.Product));
            if (batch.Count < MaxPageSize)
            {
                return products;
            }
        }
    }

    /// <summary>readCustomerByReference; null when there is no such customer.</summary>
    public async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken) =>
        (await GetAsync<CustomerResponse>($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken))?.Customer;

    /// <summary>createCustomer</summary>
    public async Task<MaxioCustomer> CreateCustomerAsync(CreateCustomer customer, CancellationToken cancellationToken) =>
        (await PostAsync<CreateCustomerRequest, CustomerResponse>("customers.json", new(customer), cancellationToken)).Customer;

    /// <summary>listCustomerSubscriptions; the spec defines no pagination for this operation.</summary>
    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        var path = $"customers/{customerId}/subscriptions.json";
        var subscriptions = await GetAsync<List<SubscriptionResponse>>(path, cancellationToken) ?? throw NotFound(path);
        return subscriptions.Select(item => item.Subscription).ToList();
    }

    /// <summary>findSubscription; null when there is no such subscription.</summary>
    public async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken) =>
        (await GetAsync<SubscriptionResponse>($"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken))?.Subscription;

    /// <summary>createSubscription</summary>
    public async Task<MaxioSubscription> CreateSubscriptionAsync(CreateSubscription subscription, CancellationToken cancellationToken) =>
        (await PostAsync<CreateSubscriptionRequest, SubscriptionResponse>("subscriptions.json", new(subscription), cancellationToken)).Subscription;

    private Task<T?> GetAsync<T>(string uri, CancellationToken cancellationToken) where T : class =>
        SendAsync<T>(new HttpRequestMessage(HttpMethod.Get, uri), cancellationToken);

    private async Task<TResponse> PostAsync<TRequest, TResponse>(string uri, TRequest body, CancellationToken cancellationToken) where TResponse : class
    {
        var request = new HttpRequestMessage(HttpMethod.Post, uri) { Content = JsonContent.Create(body, options: JsonOptions) };
        return await SendAsync<TResponse>(request, cancellationToken) ?? throw NotFound(uri);
    }

    /// <returns>The response body, or null for 404 Not Found.</returns>
    private async Task<T?> SendAsync<T>(HttpRequestMessage request, CancellationToken cancellationToken) where T : class
    {
        // The query string is left out of diagnostics because references contain user names.
        var operation = $"{request.Method} {request.RequestUri!.OriginalString.Split('?')[0]}";
        try
        {
            using (request)
            using (var response = await _httpClient.SendAsync(request, cancellationToken))
            {
                if (response.IsSuccessStatusCode)
                {
                    return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken)
                        ?? throw new BillingUnavailableException($"Maxio returned an empty body for {operation}.");
                }

                switch (response.StatusCode)
                {
                    case HttpStatusCode.NotFound:
                        return null;
                    case HttpStatusCode.UnprocessableEntity:
                        throw new MaxioValidationException(ParseErrors(await response.Content.ReadAsStringAsync(cancellationToken)));
                    default:
                        var requestId = response.Headers.TryGetValues("X-Request-Id", out var values) ? values.First() : "none";
                        throw new BillingUnavailableException($"Maxio returned {(int)response.StatusCode} for {operation} (request id: {requestId}).");
                }
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or NotSupportedException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new BillingUnavailableException($"Maxio request failed: {operation}.", ex);
        }
    }

    /// <summary>
    /// Reads the spec's 422 models, whose "errors" is either a list of messages or a map of field to message(s).
    /// </summary>
    private static IReadOnlyList<string> ParseErrors(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("errors", out var errors)
                ? Flatten(errors).ToList()
                : Array.Empty<string>();
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }

        static IEnumerable<string> Flatten(JsonElement element) => element.ValueKind switch
        {
            JsonValueKind.String => new[] { element.GetString()! },
            JsonValueKind.Array => element.EnumerateArray().SelectMany(Flatten),
            JsonValueKind.Object => element.EnumerateObject().SelectMany(property => Flatten(property.Value).Select(message => $"{property.Name}: {message}")),
            _ => Array.Empty<string>()
        };
    }

    private static BillingUnavailableException NotFound(string path) =>
        new($"Maxio returned 404 for {path}. Check the Maxio site and product family configuration.");
}

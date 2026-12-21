using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public interface IMaxioClient
{
    Task<IReadOnlyList<MaxioProduct>> ListProductsInFamilyAsync(string familyHandle, CancellationToken cancellationToken = default);
    Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default);
    Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerCreate customer, string uniquenessToken, CancellationToken cancellationToken = default);
    Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default);
    Task<MaxioSubscription> CreateSubscriptionAsync(MaxioSubscriptionCreate subscription, string uniquenessToken, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);
}

/// <summary>
/// Typed client for Maxio Advanced Billing. Documented contract:
/// base https://{subdomain}.chargify.com, HTTP Basic with the API key as username and
/// "X" as password, JSON resource envelopes, and top-level uniqueness_token for writes.
/// </summary>
public sealed class MaxioClient : IMaxioClient
{
    private const int PageSize = 200;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _client;

    public MaxioClient(HttpClient client, IOptions<MaxioSettings> options)
    {
        var settings = options.Value;

        if (string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            throw new InvalidOperationException(
                "Maxio:ApiKey is not configured. Set it with user-secrets or MAXIO_API_KEY.");
        }

        if (!Uri.TryCreate(settings.ResolveBaseUrl(), UriKind.Absolute, out var baseAddress))
        {
            throw new InvalidOperationException("Maxio:BaseUrl / Maxio:Subdomain does not form a valid absolute URL.");
        }

        // Relative resource paths must resolve beneath the configured base, including
        // when an override points at a path rather than a host root.
        if (!baseAddress.AbsolutePath.EndsWith('/'))
        {
            baseAddress = new Uri(baseAddress.AbsoluteUri + "/", UriKind.Absolute);
        }

        client.BaseAddress = baseAddress;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(Encoding.ASCII.GetBytes($"{settings.ApiKey}:X")));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        _client = client;
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsInFamilyAsync(
        string familyHandle,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(familyHandle))
        {
            throw new InvalidOperationException("Maxio:ProductFamilyHandle is not configured.");
        }

        // Maxio accepts either a numeric family id or a handle prefixed with "handle:".
        // Handles are the stable identifier across catalog re-seeds.
        var path = $"product_families/handle:{Uri.EscapeDataString(familyHandle)}/products.json";
        var products = new List<MaxioProduct>();

        for (var page = 1; ; page++)
        {
            var pageUrl = $"{path}?page={page}&per_page={PageSize}";
            var envelopes = await SendAsync<List<MaxioProductEnvelope>>(
                HttpMethod.Get, pageUrl, body: null, cancellationToken, allowNotFound: false) ?? new();

            products.AddRange(envelopes.Where(e => e.Product is not null).Select(e => e.Product!));

            if (envelopes.Count < PageSize)
            {
                break;
            }
        }

        return products;
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(
        string reference,
        CancellationToken cancellationToken = default)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var envelope = await SendAsync<MaxioCustomerEnvelope>(
            HttpMethod.Get, path, body: null, cancellationToken, allowNotFound: true);
        return envelope?.Customer;
    }

    public Task<MaxioCustomer> CreateCustomerAsync(
        MaxioCustomerCreate customer,
        string uniquenessToken,
        CancellationToken cancellationToken = default)
    {
        var payload = new { customer, uniqueness_token = uniquenessToken };
        return SendRequiredAsync<MaxioCustomerEnvelope, MaxioCustomer>(
            HttpMethod.Post, "customers.json", payload, cancellationToken,
            envelope => envelope.Customer, "customer");
    }

    public async Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(
        string reference,
        CancellationToken cancellationToken = default)
    {
        var path = $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var envelope = await SendAsync<MaxioSubscriptionEnvelope>(
            HttpMethod.Get, path, body: null, cancellationToken, allowNotFound: true);
        return envelope?.Subscription;
    }

    public Task<MaxioSubscription> CreateSubscriptionAsync(
        MaxioSubscriptionCreate subscription,
        string uniquenessToken,
        CancellationToken cancellationToken = default)
    {
        var payload = new { subscription, uniqueness_token = uniquenessToken };
        return SendRequiredAsync<MaxioSubscriptionEnvelope, MaxioSubscription>(
            HttpMethod.Post, "subscriptions.json", payload, cancellationToken,
            envelope => envelope.Subscription, "subscription");
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(
        long customerId,
        CancellationToken cancellationToken = default)
    {
        var envelopes = await SendAsync<List<MaxioSubscriptionEnvelope>>(
            HttpMethod.Get, $"customers/{customerId}/subscriptions.json",
            body: null, cancellationToken, allowNotFound: false) ?? new();

        return envelopes.Where(e => e.Subscription is not null)
            .Select(e => e.Subscription!)
            .ToList();
    }

    private async Task<T?> SendAsync<T>(
        HttpMethod method,
        string path,
        object? body,
        CancellationToken cancellationToken,
        bool allowNotFound)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body, JsonOptions), Encoding.UTF8, "application/json");
        }

        using var response = await _client.SendAsync(request, cancellationToken);

        if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
        {
            return default;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw await MaxioApiException.FromResponseAsync(response, cancellationToken);
        }

        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        return string.IsNullOrWhiteSpace(json)
            ? default
            : JsonSerializer.Deserialize<T>(json, JsonOptions);
    }

    private async Task<TResource> SendRequiredAsync<TEnvelope, TResource>(
        HttpMethod method,
        string path,
        object body,
        CancellationToken cancellationToken,
        Func<TEnvelope, TResource?> select,
        string resourceName)
    {
        var envelope = await SendAsync<TEnvelope>(method, path, body, cancellationToken, allowNotFound: false);
        if (envelope is null || select(envelope) is not { } resource)
        {
            throw new InvalidOperationException($"Maxio response for {path} did not contain a {resourceName}.");
        }

        return resource;
    }
}

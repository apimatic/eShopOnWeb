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

namespace Microsoft.eShopWeb.PublicApi.Subscriptions.Maxio;

/// <summary>
/// Low-level Billing API client. The API is documented at the maxio-docs MCP server;
/// all paths, payload shapes and authentication follow those docs.
/// </summary>
public interface IMaxioClient
{
    Task<IReadOnlyList<MaxioProduct>> ListProductsInFamilyAsync(string familyHandle, CancellationToken cancellationToken);
    Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken);
    Task<MaxioCustomer> CreateCustomerAsync(string reference, string firstName, string lastName, string email, string uniquenessToken, CancellationToken cancellationToken);
    Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken);
    Task<MaxioSubscription> CreateSubscriptionAsync(string productHandle, string customerId, string reference, string uniquenessToken, CancellationToken cancellationToken);
    Task<MaxioSubscription?> GetSubscriptionAsync(string subscriptionId, CancellationToken cancellationToken);
    Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(string customerId, CancellationToken cancellationToken);
}

public sealed class MaxioClient : IMaxioClient
{
    // The Billing API limits a site to four concurrent calls.
    private static readonly SemaphoreSlim ConcurrencyGate = new(4, 4);
    private static readonly int[] BackoffSeconds = { 2, 5, 15 };
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        NumberHandling = JsonNumberHandling.AllowReadingFromString
    };

    private readonly HttpClient _httpClient;

    public MaxioClient(HttpClient httpClient, IOptions<MaxioSettings> settings)
    {
        var config = settings.Value;
        config.Validate();

        var baseUrl = config.ResolveBaseUrl();
        _httpClient = httpClient;
        _httpClient.BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/", UriKind.Absolute);
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        // Billing API direct auth: API key as username, literal "X" as password (TLS required).
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(Encoding.ASCII.GetBytes($"{config.ApiKey}:X")));
        _httpClient.Timeout = TimeSpan.FromSeconds(120);
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsInFamilyAsync(string familyHandle, CancellationToken cancellationToken)
    {
        var products = new List<MaxioProduct>();
        const int perPage = 200;
        var handlePath = "handle:" + Uri.EscapeDataString(familyHandle);

        for (var page = 1; page <= 50; page++)
        {
            var path = $"product_families/{handlePath}/products.json?page={page}&per_page={perPage}";
            var batch = await SendAsync<List<ProductEnvelope>>(HttpMethod.Get, path, null, cancellationToken, notFoundIsNull: true)
                        ?? new List<ProductEnvelope>();

            products.AddRange(batch.Where(item => item.Product is not null).Select(item => item.Product!));
            if (batch.Count < perPage)
            {
                break;
            }
        }

        return products;
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var envelope = await SendAsync<CustomerEnvelope>(HttpMethod.Get, path, null, cancellationToken, notFoundIsNull: true);
        return envelope?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(string reference, string firstName, string lastName, string email, string uniquenessToken, CancellationToken cancellationToken)
    {
        var payload = new
        {
            customer = new
            {
                first_name = firstName,
                last_name = lastName,
                email,
                reference
            },
            uniqueness_token = uniquenessToken
        };

        var envelope = await SendAsync<CustomerEnvelope>(HttpMethod.Post, "customers.json", payload, cancellationToken);
        return envelope?.Customer ?? throw new InvalidOperationException("Maxio did not return a customer after creation.");
    }

    public async Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var envelope = await SendAsync<SubscriptionEnvelope>(HttpMethod.Get, path, null, cancellationToken, notFoundIsNull: true);
        return envelope?.Subscription;
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(string productHandle, string customerId, string reference, string uniquenessToken, CancellationToken cancellationToken)
    {
        // The seeded plans do not require a payment profile. "remittance" is the
        // documented collection method for cardless signup; no card data is handled here.
        var payload = new
        {
            subscription = new
            {
                product_handle = productHandle,
                customer_id = customerId,
                reference,
                payment_collection_method = "remittance"
            },
            uniqueness_token = uniquenessToken
        };

        var envelope = await SendAsync<SubscriptionEnvelope>(HttpMethod.Post, "subscriptions.json", payload, cancellationToken);
        return envelope?.Subscription ?? throw new InvalidOperationException("Maxio did not return a subscription after creation.");
    }

    public async Task<MaxioSubscription?> GetSubscriptionAsync(string subscriptionId, CancellationToken cancellationToken)
    {
        var path = $"subscriptions/{Uri.EscapeDataString(subscriptionId)}.json";
        var envelope = await SendAsync<SubscriptionEnvelope>(HttpMethod.Get, path, null, cancellationToken, notFoundIsNull: true);
        return envelope?.Subscription;
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(string customerId, CancellationToken cancellationToken)
    {
        var path = $"customers/{Uri.EscapeDataString(customerId)}/subscriptions.json";
        var subscriptions = await SendAsync<List<SubscriptionEnvelope>>(HttpMethod.Get, path, null, cancellationToken, notFoundIsNull: true)
                            ?? new List<SubscriptionEnvelope>();
        return subscriptions.Where(item => item.Subscription is not null).Select(item => item.Subscription!).ToList();
    }

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, object? payload, CancellationToken cancellationToken, bool notFoundIsNull = false)
        where T : class
    {
        for (var attempt = 0; ; attempt++)
        {
            await ConcurrencyGate.WaitAsync(cancellationToken);
            HttpResponseMessage? response = null;
            try
            {
                using var request = new HttpRequestMessage(method, path);
                if (payload is not null)
                {
                    request.Content = new StringContent(JsonSerializer.Serialize(payload, JsonOptions), Encoding.UTF8, "application/json");
                }

                response = await _httpClient.SendAsync(request, cancellationToken);

                if (response.StatusCode == HttpStatusCode.TooManyRequests && attempt < BackoffSeconds.Length)
                {
                    var delay = GetRetryAfter(response) ?? TimeSpan.FromSeconds(BackoffSeconds[attempt]);
                    response.Dispose();
                    response = null;
                    await ConcurrencyGate.ReleaseAsyncSafe(cancellationToken, delay);
                    continue;
                }

                if (notFoundIsNull && response.StatusCode == HttpStatusCode.NotFound)
                {
                    return null;
                }

                if (!response.IsSuccessStatusCode)
                {
                    var errors = await ReadErrorsAsync(response, cancellationToken);
                    throw new MaxioApiException(response.StatusCode, errors, path);
                }

                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                if (string.IsNullOrWhiteSpace(body))
                {
                    return null;
                }

                return JsonSerializer.Deserialize<T>(body, JsonOptions);
            }
            finally
            {
                response?.Dispose();
                ConcurrencyGate.Release();
            }
        }
    }

    private static TimeSpan? GetRetryAfter(HttpResponseMessage response)
    {
        var value = response.Headers.RetryAfter?.Delta;
        if (value.HasValue && value.Value >= TimeSpan.Zero && value.Value <= TimeSpan.FromMinutes(5))
        {
            return value;
        }

        return null;
    }

    private static async Task<IReadOnlyList<string>> ReadErrorsAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(body))
        {
            return Array.Empty<string>();
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (!document.RootElement.TryGetProperty("errors", out var errors))
            {
                return new[] { Truncate(body) };
            }

            if (errors.ValueKind == JsonValueKind.Array)
            {
                return errors.EnumerateArray()
                    .Select(item => item.ValueKind == JsonValueKind.String ? item.GetString() ?? string.Empty : item.GetRawText())
                    .Where(message => !string.IsNullOrWhiteSpace(message))
                    .ToList();
            }

            if (errors.ValueKind == JsonValueKind.Object)
            {
                return errors.EnumerateObject()
                    .SelectMany(property => property.Value.ValueKind == JsonValueKind.Array
                        ? property.Value.EnumerateArray().Select(item => item.GetString() ?? string.Empty)
                        : new[] { property.Value.GetString() ?? string.Empty })
                    .Where(message => !string.IsNullOrWhiteSpace(message))
                    .ToList();
            }
        }
        catch (JsonException)
        {
            // Fall through to the raw (truncated) response text.
        }

        return new[] { Truncate(body) };
    }

    private static string Truncate(string value) => value.Length <= 500 ? value : value[..500] + "…";
}

internal static class SemaphoreSlimExtensions
{
    /// <summary>
    /// Releases the concurrency slot before backing off, so a throttled request does
    /// not occupy one of the four allowed Billing API slots while waiting.
    /// </summary>
    public static async Task ReleaseAsyncSafe(this SemaphoreSlim semaphore, CancellationToken cancellationToken, TimeSpan delay)
    {
        semaphore.Release();
        try
        {
            await Task.Delay(delay, cancellationToken);
        }
        finally
        {
            await semaphore.WaitAsync(cancellationToken);
        }
    }
}

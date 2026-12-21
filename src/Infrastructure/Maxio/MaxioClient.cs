using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.Infrastructure.Maxio.WireModels;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Hand-written client for the subset of Maxio Advanced Billing operations in
/// maxio-spec/maxio/openapi.yaml that this capability needs. Paths, wrapper
/// keys, parameter names and BasicAuth scheme are taken verbatim from the spec.
/// </summary>
public sealed class MaxioClient : IMaxioClient
{
    private const int MaxAttempts = 3;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly HashSet<HttpStatusCode> TransientStatuses = new()
    {
        HttpStatusCode.RequestTimeout,
        HttpStatusCode.TooManyRequests,
        HttpStatusCode.InternalServerError,
        HttpStatusCode.BadGateway,
        HttpStatusCode.ServiceUnavailable,
        HttpStatusCode.GatewayTimeout
    };

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IOptions<MaxioSettings> _settings;
    private readonly ILogger<MaxioClient> _logger;

    public MaxioClient(IHttpClientFactory httpClientFactory, IOptions<MaxioSettings> settings, ILogger<MaxioClient> logger)
    {
        _httpClientFactory = httpClientFactory;
        _settings = settings;
        _logger = logger;
    }

    public async Task<Customer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"/customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        try
        {
            using var response = await SendAsync(HttpMethod.Get, path, null, retryGet: true, cancellationToken);
            var result = await ReadJsonAsync<CustomerResponse>(response, cancellationToken);
            return result?.Customer;
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // The spec declares only the 200 response for this operation; a 404
            // from the site means "no customer with this reference".
            return null;
        }
    }

    public async Task<Customer> CreateCustomerAsync(CreateCustomerBody customer, CancellationToken cancellationToken)
    {
        var body = new CreateCustomerRequest { Customer = customer };
        using var response = await SendAsync(HttpMethod.Post, "/customers.json", body, retryGet: false, cancellationToken);
        var result = await ReadJsonAsync<CustomerResponse>(response, cancellationToken);
        return result?.Customer ?? throw new MaxioApiException(response.StatusCode, "Maxio did not return a customer.");
    }

    public async Task<IReadOnlyList<Product>> ListProductsForFamilyAsync(string familyHandle, CancellationToken cancellationToken)
    {
        // product_family_id accepts either an id or a handle prefixed with "handle:".
        var handleSegment = "handle:" + Uri.EscapeDataString(familyHandle);
        // per_page has a maximum of 200 in the spec.
        var path = $"/product_families/{handleSegment}/products.json?page=1&per_page=200";
        using var response = await SendAsync(HttpMethod.Get, path, null, retryGet: true, cancellationToken);
        var products = await ReadJsonArrayAsync<ProductResponse>(response, cancellationToken);
        return products.Where(item => item.Product is not null).Select(item => item.Product!).ToList();
    }

    public async Task<Subscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"/subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";
        try
        {
            using var response = await SendAsync(HttpMethod.Get, path, null, retryGet: true, cancellationToken);
            var result = await ReadJsonAsync<SubscriptionResponse>(response, cancellationToken);
            return result?.Subscription;
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<Subscription> CreateSubscriptionAsync(CreateSubscriptionBody subscription, CancellationToken cancellationToken)
    {
        var body = new CreateSubscriptionRequest { Subscription = subscription };
        using var response = await SendAsync(HttpMethod.Post, "/subscriptions.json", body, retryGet: false, cancellationToken);
        var result = await ReadJsonAsync<SubscriptionResponse>(response, cancellationToken);
        return result?.Subscription ?? throw new MaxioApiException(response.StatusCode, "Maxio did not return a subscription.");
    }

    public async Task<IReadOnlyList<Subscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken)
    {
        var path = $"/customers/{customerId}/subscriptions.json";
        using var response = await SendAsync(HttpMethod.Get, path, null, retryGet: true, cancellationToken);
        var subscriptions = await ReadJsonArrayAsync<SubscriptionResponse>(response, cancellationToken);
        return subscriptions.Where(item => item.Subscription is not null).Select(item => item.Subscription!).ToList();
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body, bool retryGet, CancellationToken cancellationToken)
    {
        var client = _httpClientFactory.CreateClient(MaxioServiceCollectionExtensions.HttpClientName);
        // The factory may hand out a pooled HttpClient, so credentials are set on
        // each request rather than on the client instance.
        var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_settings.Value.ApiKey}:x"));
        var attempt = 0;

        while (true)
        {
            attempt++;
            using var request = new HttpRequestMessage(method, path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            if (body is not null)
            {
                request.Content = new StringContent(JsonSerializer.Serialize(body, JsonOptions), Encoding.UTF8, "application/json");
            }

            var response = await client.SendAsync(request, cancellationToken);

            if (response.IsSuccessStatusCode)
            {
                _logger.LogDebug("Maxio {Method} {Path} returned {Status}", method, PathWithoutQuery(path), (int)response.StatusCode);
                return response;
            }

            var message = await ReadErrorAsync(response, cancellationToken);
            _logger.LogWarning("Maxio {Method} {Path} failed with {Status}: {Message}", method, PathWithoutQuery(path), (int)response.StatusCode, message);

            if (retryGet && attempt < MaxAttempts && TransientStatuses.Contains(response.StatusCode))
            {
                response.Dispose();
                await DelayAsync(attempt, cancellationToken);
                continue;
            }

            var failure = new MaxioApiException(response.StatusCode, message);
            response.Dispose();
            throw failure;
        }
    }

    private static async Task DelayAsync(int attempt, CancellationToken cancellationToken)
    {
        var milliseconds = 200 * (1 << (attempt - 1)) + Random.Shared.Next(0, 100);
        await Task.Delay(milliseconds, cancellationToken);
    }

    private static string AsString(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString() ?? string.Empty,
        JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => element.GetRawText(),
        _ => string.Empty
    };

    private static async Task<string> ReadErrorAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(content))
        {
            return $"Maxio returned {(int)response.StatusCode} {response.ReasonPhrase}.";
        }

        try
        {
            using var document = JsonDocument.Parse(content);
            var root = document.RootElement;
            if (root.TryGetProperty("errors", out var errors))
            {
                if (errors.ValueKind == JsonValueKind.Array)
                {
                    return string.Join(" ", errors.EnumerateArray().Select(AsString).Where(s => !string.IsNullOrWhiteSpace(s)));
                }

                if (errors.ValueKind == JsonValueKind.Object)
                {
                    return string.Join(" ", errors.EnumerateObject()
                        .SelectMany(property => property.Value.ValueKind == JsonValueKind.Array
                            ? property.Value.EnumerateArray().Select(AsString)
                            : new[] { AsString(property.Value) })
                        .Where(s => !string.IsNullOrWhiteSpace(s)));
                }
            }

            if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String)
            {
                return error.GetString() ?? string.Empty;
            }
        }
        catch (JsonException)
        {
            // Non-JSON error bodies are possible; fall back to a bounded excerpt.
        }

        return content.Length <= 512 ? content : content.Substring(0, 512) + "…";
    }

    private static async Task<T?> ReadJsonAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken) where T : class
    {
        using var content = response.Content;
        var json = await content.ReadAsStringAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(json) || json == "null")
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new MaxioApiException(response.StatusCode, "Maxio returned an unreadable response.", json, ex);
        }
    }

    private static async Task<IReadOnlyList<T>> ReadJsonArrayAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken) where T : class
    {
        using var content = response.Content;
        var json = await content.ReadAsStringAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(json) || json == "null")
        {
            return Array.Empty<T>();
        }

        try
        {
            return JsonSerializer.Deserialize<List<T>>(json, JsonOptions) ?? new List<T>();
        }
        catch (JsonException ex)
        {
            throw new MaxioApiException(response.StatusCode, "Maxio returned an unreadable response.", json, ex);
        }
    }

    private static string PathWithoutQuery(string path)
    {
        var index = path.IndexOf('?');
        return index < 0 ? path : path.Substring(0, index);
    }
}

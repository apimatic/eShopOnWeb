using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// <see cref="IMaxioBillingClient"/> implementation backed by an <see cref="HttpClient"/>
/// whose base address is configured in DI from <see cref="MaxioOptions"/>.
/// </summary>
/// <remarks>
/// Authentication is HTTP Basic with the API key as the username and the literal "X" as the
/// password, per the Maxio Billing API authentication documentation. All requests and
/// responses are JSON.
/// </remarks>
public class MaxioBillingClient : IMaxioBillingClient
{
    private const string JsonContentType = "application/json";

    private readonly HttpClient _httpClient;
    private readonly ILogger<MaxioBillingClient> _logger;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    public MaxioBillingClient(HttpClient httpClient, IOptions<MaxioOptions> options, ILogger<MaxioBillingClient> logger)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        var apiKey = options.Value.ApiKey;
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException(
                $"Maxio is not configured: '{MaxioOptions.SectionName}:ApiKey' is missing. " +
                "Provide it via .NET user-secrets or environment-specific configuration (never in the repository).");
        }

        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{apiKey}:X"));
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        _httpClient.DefaultRequestHeaders.Accept.ParseAdd(JsonContentType);
        if (!_httpClient.DefaultRequestHeaders.Contains("User-Agent"))
        {
            _httpClient.DefaultRequestHeaders.Add("User-Agent", "eShopOnWeb-PublicApi/1.0 (Maxio Billing integration)");
        }
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(string productFamilyIdOrHandle, CancellationToken cancellationToken = default)
    {
        var path = $"product_families/{EscapePathSegment(productFamilyIdOrHandle)}/products.json";
        using var response = await SendAsync(() =>
            _httpClient.GetAsync(WithQuery(path, "per_page", "200"), cancellationToken), cancellationToken);

        return await ReadListAsync<MaxioProduct>(response, "product", cancellationToken);
    }

    public async Task<IReadOnlyList<MaxioComponent>> ListComponentsAsync(string productFamilyIdOrHandle, CancellationToken cancellationToken = default)
    {
        var path = $"product_families/{EscapePathSegment(productFamilyIdOrHandle)}/components.json";
        using var response = await SendAsync(() =>
            _httpClient.GetAsync(WithQuery(path, "per_page", "200"), cancellationToken), cancellationToken);

        return await ReadListAsync<MaxioComponent>(response, "component", cancellationToken);
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var path = WithQuery("customers/lookup.json", "reference", reference);
        using var response = await SendAsync(
            () => _httpClient.GetAsync(path, cancellationToken), cancellationToken, notFoundIsNull: true);

        if (response is null)
        {
            return null;
        }

        return await ReadSingleAsync<MaxioCustomer>(response, "customer", cancellationToken);
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerCreate customer, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(
            () => _httpClient.PostAsync("customers.json", ToWrappedJsonContent("customer", customer), cancellationToken),
            cancellationToken);

        return await ReadSingleAsync<MaxioCustomer>(response, "customer", cancellationToken);
    }

    public async Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var path = WithQuery("subscriptions/lookup.json", "reference", reference);
        using var response = await SendAsync(
            () => _httpClient.GetAsync(path, cancellationToken), cancellationToken, notFoundIsNull: true);

        if (response is null)
        {
            return null;
        }

        return await ReadSingleAsync<MaxioSubscription>(response, "subscription", cancellationToken);
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioSubscriptionCreate subscription, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(
            () => _httpClient.PostAsync("subscriptions.json", ToWrappedJsonContent("subscription", subscription), cancellationToken),
            cancellationToken);

        return await ReadSingleAsync<MaxioSubscription>(response, "subscription", cancellationToken);
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(
            () => _httpClient.GetAsync($"customers/{customerId}/subscriptions.json", cancellationToken),
            cancellationToken);

        return await ReadListAsync<MaxioSubscription>(response, "subscription", cancellationToken);
    }

    #region HTTP plumbing

    private async Task<HttpResponseMessage> SendAsync(Func<Task<HttpResponseMessage>> send, CancellationToken cancellationToken, bool notFoundIsNull = false)
    {
        HttpResponseMessage response;
        try
        {
            response = await send();
        }
        catch (HttpRequestException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Maxio Billing API request failed at the transport level.");
            throw new MaxioApiException(System.Net.HttpStatusCode.BadGateway,
                new[] { $"Could not reach the Maxio Billing API: {ex.Message}" });
        }

        if (response.IsSuccessStatusCode)
        {
            return response;
        }

        var body = await SafeReadBodyAsync(response, cancellationToken);
        var errors = ExtractErrorMessages(body);

        _logger.LogWarning("Maxio Billing API responded {StatusCode}: {Errors}", (int)response.StatusCode, errors);

        if (notFoundIsNull && response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            response.Dispose();
            return null!;
        }

        // Dispose before throwing so the response/connection is not leaked on the error path.
        var statusCode = response.StatusCode;
        response.Dispose();
        throw new MaxioApiException(statusCode, errors, body);
    }

    private static async Task<string?> SafeReadBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            return await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (Exception)
        {
            // Body may be unavailable (e.g. already consumed or a stream error); callers treat
            // a null/empty body as "no error details".
            return null;
        }
    }

    private static IReadOnlyList<string> ExtractErrorMessages(string? body)
    {
        var messages = new List<string>();
        if (string.IsNullOrWhiteSpace(body))
        {
            return messages;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            CollectErrorStrings(document.RootElement, messages, depth: 0);
        }
        catch (JsonException)
        {
            // Non-JSON error body (e.g. an HTML error page) — keep the raw text.
            var trimmed = body.Trim();
            if (trimmed.Length > 0)
            {
                messages.Add(trimmed.Length > 500 ? trimmed.Substring(0, 500) : trimmed);
            }
        }

        return messages;
    }

    private static void CollectErrorStrings(JsonElement element, List<string> messages, int depth)
    {
        if (depth > 6 || messages.Count > 20)
        {
            return;
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                var text = element.GetString();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    messages.Add(text!);
                }

                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    CollectErrorStrings(item, messages, depth + 1);
                }

                break;
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    CollectErrorStrings(property.Value, messages, depth + 1);
                }

                break;
        }
    }

    /// <summary>
    /// Serializes a create payload wrapped in its top-level resource key, as required by the
    /// Maxio Billing API create endpoints (e.g. <c>{"customer":{...}}</c>,
    /// <c>{"subscription":{...}}</c>).
    /// </summary>
    private static StringContent ToWrappedJsonContent<T>(string rootName, T value)
    {
        var wrapped = new Dictionary<string, T> { [rootName] = value };
        var json = JsonSerializer.Serialize(wrapped, SerializerOptions);
        return new StringContent(json, Encoding.UTF8, JsonContentType);
    }

    private static string WithQuery(string path, string name, string value) =>
        $"{path}?{name}={Uri.EscapeDataString(value)}";

    /// <summary>
    /// Escapes a URL path segment while preserving the characters Maxio expects to see
    /// literally in ids and <c>handle:</c>-prefixed handles (notably the colon).
    /// </summary>
    private static string EscapePathSegment(string segment)
    {
        var builder = new StringBuilder(segment.Length);
        foreach (var chunk in segment.Split('/'))
        {
            if (builder.Length > 0)
            {
                builder.Append('/');
            }

            foreach (var c in chunk)
            {
                if (char.IsLetterOrDigit(c) || c is '-' or '_' or '.' or ':' or '~')
                {
                    builder.Append(c);
                }
                else
                {
                    builder.Append(Uri.EscapeDataString(c.ToString()));
                }
            }
        }

        return builder.ToString();
    }

    #endregion

    #region Response parsing

    private static async Task<T> ReadSingleAsync<T>(HttpResponseMessage response, string propertyName, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

        if (document.RootElement.ValueKind == JsonValueKind.Object &&
            document.RootElement.TryGetProperty(propertyName, out var property) &&
            property.ValueKind == JsonValueKind.Object)
        {
            return property.Deserialize<T>(SerializerOptions)
                   ?? throw new MaxioApiException(response.StatusCode,
                       new[] { $"Unexpected Maxio response shape: could not deserialize '{propertyName}'." });
        }

        throw new MaxioApiException(response.StatusCode,
            new[] { $"Unexpected Maxio response shape: missing '{propertyName}' object." });
    }

    private static async Task<IReadOnlyList<T>> ReadListAsync<T>(HttpResponseMessage response, string propertyName, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

        // Billing API list endpoints return either a bare array of envelopes or an object
        // with an "items" array of envelopes. Both shapes are accepted.
        JsonElement envelopes;
        var root = document.RootElement;
        if (root.ValueKind == JsonValueKind.Array)
        {
            envelopes = root;
        }
        else if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            envelopes = items;
        }
        else if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty(propertyName, out var single) && single.ValueKind == JsonValueKind.Object)
        {
            var one = single.Deserialize<T>(SerializerOptions);
            return one is null ? Array.Empty<T>() : new[] { one };
        }
        else
        {
            return Array.Empty<T>();
        }

        var results = new List<T>();
        foreach (var envelope in envelopes.EnumerateArray())
        {
            if (envelope.ValueKind == JsonValueKind.Object &&
                envelope.TryGetProperty(propertyName, out var item) &&
                item.ValueKind == JsonValueKind.Object)
            {
                var parsed = item.Deserialize<T>(SerializerOptions);
                if (parsed is not null)
                {
                    results.Add(parsed);
                }
            }
        }

        return results;
    }

    #endregion
}
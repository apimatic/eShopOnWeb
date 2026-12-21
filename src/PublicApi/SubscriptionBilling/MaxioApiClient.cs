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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

/// <summary>
/// Billing API allows at most four concurrent calls per subdomain. A singleton limiter
/// keeps every request made by this app within that budget.
/// </summary>
public sealed class MaxioRequestLimiter
{
    public SemaphoreSlim Semaphore { get; } = new(4, 4);
}

/// <summary>
/// Typed client for the Maxio Billing API. Uses HTTP Basic authentication (API key as
/// the user name, "X" as the password) and the .json endpoints documented by Maxio.
/// The API key is only ever placed in an outbound Authorization header; it is never logged.
/// </summary>
public sealed class MaxioApiClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly MaxioOptions _options;
    private readonly MaxioRequestLimiter _limiter;
    private readonly ILogger<MaxioApiClient> _logger;

    public MaxioApiClient(
        HttpClient httpClient,
        IOptions<MaxioOptions> options,
        MaxioRequestLimiter limiter,
        ILogger<MaxioApiClient> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _limiter = limiter;
        _logger = logger;
    }

    /// <summary>GET a single wrapped resource, e.g. {"subscription": {...}}.</summary>
    public async Task<T?> GetSingleAsync<T>(
        string path,
        string wrapperKey,
        CancellationToken cancellationToken,
        bool allowNotFound = false) where T : class
    {
        var (document, notFound) = await SendAsync(HttpMethod.Get, path, null, allowNotFound, cancellationToken);
        using (document)
        {
            if (notFound)
            {
                return null;
            }

            return Unwrap<T>(document.RootElement, wrapperKey);
        }
    }

    /// <summary>
    /// GET a list resource. Maxio represents lists either as an array of wrapper objects
    /// ([{"subscription": {...}}]) or as {"items": [...]}, so both shapes are accepted.
    /// </summary>
    public async Task<IReadOnlyList<T>> GetCollectionAsync<T>(
        string path,
        string wrapperKey,
        CancellationToken cancellationToken) where T : class
    {
        var (document, _) = await SendAsync(HttpMethod.Get, path, null, false, cancellationToken);
        using (document)
        {
            return ParseCollection<T>(document.RootElement, wrapperKey);
        }
    }

    /// <summary>
    /// POST a wrapped resource with a unique token as a sibling of the wrapper, as
    /// required by the Maxio duplicate-prevention contract.
    /// </summary>
    public async Task<T> PostSingleAsync<T>(
        string path,
        string wrapperKey,
        object attributes,
        string uniquenessToken,
        CancellationToken cancellationToken) where T : class
    {
        var payload = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            [wrapperKey] = attributes,
            ["uniqueness_token"] = uniquenessToken
        }, JsonOptions);

        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        var (document, _) = await SendAsync(HttpMethod.Post, path, content, false, cancellationToken);
        using (document)
        {
            return Unwrap<T>(document.RootElement, wrapperKey)
                ?? throw new MaxioApiException(HttpStatusCode.InternalServerError, new[] { $"Maxio response did not contain '{wrapperKey}'" });
        }
    }

    private async Task<(JsonDocument Document, bool NotFound)> SendAsync(
        HttpMethod method,
        string path,
        HttpContent? content,
        bool allowNotFound,
        CancellationToken cancellationToken)
    {
        await _limiter.Semaphore.WaitAsync(cancellationToken);
        try
        {
            using var request = new HttpRequestMessage(method, path) { Content = content };
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            var basic = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_options.ApiKey}:X"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);

            _logger.LogDebug("Maxio request {Method} {Path}", method, path);

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);

            if (response.StatusCode == HttpStatusCode.NotFound && allowNotFound)
            {
                return (JsonDocument.Parse("{}"), true);
            }

            if (!response.IsSuccessStatusCode)
            {
                var errors = ParseErrors(body);
                _logger.LogWarning("Maxio request {Method} {Path} failed with {StatusCode}", method, path, response.StatusCode);
                throw new MaxioApiException(response.StatusCode, errors, response.Headers.RetryAfter?.Delta);
            }

            return (string.IsNullOrWhiteSpace(body)
                ? JsonDocument.Parse("{}")
                : JsonDocument.Parse(body), false);
        }
        finally
        {
            _limiter.Semaphore.Release();
        }
    }

    private static T? Unwrap<T>(JsonElement root, string wrapperKey) where T : class
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return root.Deserialize<T>(JsonOptions);
        }

        if (root.TryGetProperty(wrapperKey, out var wrapped) && wrapped.ValueKind == JsonValueKind.Object)
        {
            return wrapped.Deserialize<T>(JsonOptions);
        }

        return root.Deserialize<T>(JsonOptions);
    }

    private static IReadOnlyList<T> ParseCollection<T>(JsonElement root, string wrapperKey) where T : class
    {
        IEnumerable<JsonElement> items;
        if (root.ValueKind == JsonValueKind.Array)
        {
            items = root.EnumerateArray();
        }
        else if (root.ValueKind == JsonValueKind.Object &&
                 root.TryGetProperty("items", out var itemsElement) &&
                 itemsElement.ValueKind == JsonValueKind.Array)
        {
            items = itemsElement.EnumerateArray();
        }
        else
        {
            return Array.Empty<T>();
        }

        var result = new List<T>();
        foreach (var item in items)
        {
            var element = item.ValueKind == JsonValueKind.Object &&
                          item.TryGetProperty(wrapperKey, out var wrapped)
                ? wrapped
                : item;

            var value = element.Deserialize<T>(JsonOptions);
            if (value is not null)
            {
                result.Add(value);
            }
        }

        return result;
    }

    private static IReadOnlyList<string> ParseErrors(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return Array.Empty<string>();
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.TryGetProperty("errors", out var errors) &&
                errors.ValueKind == JsonValueKind.Array)
            {
                return errors.EnumerateArray()
                    .Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() ?? string.Empty : e.GetRawText())
                    .Where(e => !string.IsNullOrWhiteSpace(e))
                    .ToList();
            }

            if (document.RootElement.TryGetProperty("error", out var single) && single.ValueKind == JsonValueKind.String)
            {
                return new[] { single.GetString() ?? string.Empty };
            }
        }
        catch (JsonException)
        {
            // Fall through to the raw body below.
        }

        return new[] { body.Length > 300 ? body[..300] : body };
    }
}

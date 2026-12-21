using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioClient : IMaxioClient
{
    // Billing API limits a site to four concurrent in-flight calls (see error-handling docs).
    private static readonly SemaphoreSlim ConcurrencyGate = new(4, 4);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly ILogger<MaxioClient> _logger;

    public MaxioClient(HttpClient httpClient, IOptions<MaxioSettings> settings, ILogger<MaxioClient> logger)
    {
        _httpClient = httpClient;
        _logger = logger;

        var apiKey = settings.Value.ApiKey;
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new MaxioConfigurationException("Maxio:ApiKey is required.");
        }

        // Billing API uses HTTP Basic: API key as username, "X" as password.
        var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{apiKey}:X"));
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
    }

    public static Uri BuildBaseAddress(MaxioSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            if (!Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var configured) ||
                (configured.Scheme != Uri.UriSchemeHttps && configured.Scheme != Uri.UriSchemeHttp))
            {
                throw new MaxioConfigurationException("Maxio:BaseUrl must be an absolute HTTP(S) URL.");
            }

            // Use the configured address as-is (only normalize a trailing slash so relative paths resolve).
            return new Uri(configured.AbsoluteUri.TrimEnd('/') + "/", UriKind.Absolute);
        }

        if (string.IsNullOrWhiteSpace(settings.Subdomain) ||
            !Regex.IsMatch(settings.Subdomain, "^[A-Za-z0-9][A-Za-z0-9-]*$"))
        {
            throw new MaxioConfigurationException(
                "Maxio:Subdomain is required when Maxio:BaseUrl is not set.");
        }

        return new Uri($"https://{settings.Subdomain}.chargify.com/", UriKind.Absolute);
    }

    public async Task<T?> GetAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        using var response = await SendWithRetryAsync(
            () => new HttpRequestMessage(HttpMethod.Get, path), path, cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await ThrowOnFailureAsync(response, path, cancellationToken);

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions, cancellationToken)
               ?? throw new MaxioApiException(response.StatusCode, path, new[] { "empty response body" });
    }

    public async Task<T> PostAsync<T>(string path, object body, string uniquenessToken, CancellationToken cancellationToken) where T : class
    {
        // Maxio accepts the resource at the root of the body and a top-level uniqueness_token.
        // Remove exactly one closing brace (TrimEnd would remove nested braces too).
        var serialized = JsonSerializer.Serialize(body, JsonOptions);
        var payload = serialized[..^1];
        var merged = $"{payload},\"uniqueness_token\":{JsonSerializer.Serialize(uniquenessToken)}}}";

        using var response = await SendWithRetryAsync(
            () => new HttpRequestMessage(HttpMethod.Post, path)
            {
                Content = new StringContent(merged, Encoding.UTF8, "application/json")
            },
            path,
            cancellationToken);
        await ThrowOnFailureAsync(response, path, cancellationToken);

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions, cancellationToken)
               ?? throw new MaxioApiException(response.StatusCode, path, new[] { "empty response body" });
    }

    private async Task<HttpResponseMessage> SendWithRetryAsync(
        Func<HttpRequestMessage> requestFactory, string path, CancellationToken cancellationToken)
    {
        await ConcurrencyGate.WaitAsync(cancellationToken);
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                using var request = requestFactory();
                var response = await _httpClient.SendAsync(request, cancellationToken);

                // Billing API documents 429 as a signal to slow down, never to parallelize more.
                if (response.StatusCode == HttpStatusCode.TooManyRequests && attempt < 2)
                {
                    var delay = GetRetryAfter(response) ?? TimeSpan.FromSeconds(1 << attempt);
                    _logger.LogWarning("Maxio throttled {Path}; retrying in {Delay}", path, delay);
                    response.Dispose();
                    await Task.Delay(delay, cancellationToken);
                    continue;
                }

                return response;
            }
        }
        finally
        {
            ConcurrencyGate.Release();
        }
    }

    private static TimeSpan? GetRetryAfter(HttpResponseMessage response)
    {
        var value = response.Headers.RetryAfter;
        if (value?.Delta is { } delta)
        {
            return delta;
        }

        if (value?.Date is { } date)
        {
            var remaining = date - DateTimeOffset.UtcNow;
            if (remaining > TimeSpan.Zero)
            {
                return remaining;
            }
        }

        return null;
    }

    private static async Task ThrowOnFailureAsync(
        HttpResponseMessage response, string path, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        IReadOnlyList<string> errors;
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        try
        {
            errors = ParseErrors(body);
        }
        catch (JsonException)
        {
            errors = new[] { Trim(body) };
        }

        throw new MaxioApiException(response.StatusCode, path, errors);
    }

    private static IReadOnlyList<string> ParseErrors(string body)
    {
        using var document = JsonDocument.Parse(body);
        if (!document.RootElement.TryGetProperty("errors", out var element))
        {
            return new[] { Trim(body) };
        }

        var errors = new List<string>();
        switch (element.ValueKind)
        {
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        errors.Add(item.GetString() ?? string.Empty);
                    }
                    else if (item.ValueKind == JsonValueKind.Object)
                    {
                        errors.AddRange(item.EnumerateObject().Select(p => p.Value.ToString()));
                    }
                }
                break;
            case JsonValueKind.Object:
                errors.AddRange(element.EnumerateObject().Select(p => p.Value.ToString()));
                break;
            case JsonValueKind.String:
                errors.Add(element.GetString() ?? string.Empty);
                break;
        }

        return errors.Count == 0 ? new[] { Trim(body) } : errors;
    }

    private static string Trim(string value) =>
        value.Length <= 300 ? value : value[..300] + "...";
}

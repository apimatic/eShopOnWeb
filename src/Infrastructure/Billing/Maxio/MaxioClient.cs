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

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Raw JSON result of a Maxio API call. Maxio wraps single resources in a one-key
/// object ({"customer": {...}}) and returns bare arrays for list endpoints.
/// </summary>
public sealed class MaxioResponse
{
    public MaxioResponse(int statusCode, JsonElement? json, IReadOnlyList<string> errors, string? rawContent)
    {
        StatusCode = statusCode;
        Json = json;
        Errors = errors;
        RawContent = rawContent;
    }

    public int StatusCode { get; }

    public JsonElement? Json { get; }

    public IReadOnlyList<string> Errors { get; }

    public string? RawContent { get; }

    public bool IsSuccessStatusCode => StatusCode is >= 200 and < 300;

    public MaxioResponse ThrowIfNotSuccess()
    {
        if (!IsSuccessStatusCode)
        {
            throw new MaxioApiException(StatusCode, Errors);
        }
        return this;
    }
}

/// <summary>
/// Thin HTTP client for the Maxio (Chargify) Advanced Billing API.
///
/// Contract facts verified against the official Maxio documentation
/// (developers.maxio.com):
///  - Base address is the site's own subdomain: https://{site}.chargify.com (no /api/v2 prefix);
///    resources are selected by appending ".json".
///  - Authentication is HTTP Basic with the site API key as the username and any
///    single character as the password.
///  - Errors are returned as {"errors": ["..."]} with 422 (validation), 409
///    (duplicate-prevention token reuse), 429 (abuse throttling) and 5xx statuses.
///  - At most 4 concurrent requests per subdomain are allowed; a 120-second
///    per-request timeout applies.
/// </summary>
public sealed class MaxioClient
{
    public static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    private const int MaxGetRetries = 2;
    private static readonly TimeSpan[] RetryDelays =
    {
        TimeSpan.FromMilliseconds(500),
        TimeSpan.FromMilliseconds(1500)
    };

    private readonly HttpClient _httpClient;
    private readonly ILogger<MaxioClient> _logger;

    public MaxioClient(HttpClient httpClient, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        var maxioOptions = options.Value;
        _logger = logger;
        _httpClient = httpClient;

        httpClient.BaseAddress = maxioOptions.ResolveBaseUri();

        if (string.IsNullOrWhiteSpace(maxioOptions.ApiKey))
        {
            throw new InvalidOperationException("Maxio billing is not configured: set Maxio:ApiKey.");
        }

        // Maxio authenticates with HTTP Basic: username = site API key, password = any
        // single character (documented at developers.maxio.com/http/getting-started/authentication).
        var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{maxioOptions.ApiKey}:x"));
        httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);

        httpClient.Timeout = TimeSpan.FromSeconds(120);
    }

    /// <summary>GET a JSON resource; throws <see cref="MaxioApiException"/> on non-2xx after retries.</summary>
    public async Task<MaxioResponse> GetAsync(string path, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(HttpMethod.Get, path, body: null, retryable: true, cancellationToken);
        return response.ThrowIfNotSuccess();
    }

    /// <summary>
    /// GET a JSON resource, returning null when Maxio answers 404 (used for
    /// reference lookups, where "not found" is an expected outcome).
    /// </summary>
    public async Task<JsonElement?> GetOrNullAsync(string path, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(HttpMethod.Get, path, body: null, retryable: true, cancellationToken);
        if (response.StatusCode == 404)
        {
            return null;
        }
        return response.ThrowIfNotSuccess().Json;
    }

    /// <summary>POST a JSON body; the caller inspects the status (409/422 are meaningful).</summary>
    public Task<MaxioResponse> PostAsync(string path, object body, CancellationToken cancellationToken = default)
        => SendAsync(HttpMethod.Post, path, body, retryable: false, cancellationToken);

    private async Task<MaxioResponse> SendAsync(HttpMethod method, string path, object? body, bool retryable, CancellationToken cancellationToken)
    {
        var maxAttempts = retryable ? MaxGetRetries + 1 : 1;

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var response = await SendOnceAsync(method, path, body, cancellationToken);
                if (attempt >= maxAttempts || !IsRetryableStatus(response.StatusCode))
                {
                    return response;
                }
                _logger.LogWarning("Maxio API returned HTTP {StatusCode} for {Method} {Path}; retrying ({Attempt}/{MaxAttempts}).",
                    response.StatusCode, method.Method, path, attempt, maxAttempts);
            }
            catch (Exception ex) when (attempt < maxAttempts && retryable && IsTransientException(ex, cancellationToken))
            {
                _logger.LogWarning(ex, "Maxio API call {Method} {Path} failed transiently; retrying ({Attempt}/{MaxAttempts}).",
                    method.Method, path, attempt, maxAttempts);
            }

            await Task.Delay(RetryDelays[attempt - 1], cancellationToken);
        }
    }

    private async Task<MaxioResponse> SendOnceAsync(HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (body is not null)
        {
            var jsonPayload = JsonSerializer.Serialize(body, body.GetType(), SerializerOptions);
            request.Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json");
        }

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        var content = await response.Content.ReadAsStringAsync(cancellationToken);

        JsonElement? json = null;
        if (!string.IsNullOrWhiteSpace(content))
        {
            try
            {
                json = JsonDocument.Parse(content).RootElement.Clone();
            }
            catch (JsonException)
            {
                // Non-JSON body (e.g. an HTML error page from a proxy): keep the raw text.
                _logger.LogWarning("Maxio API returned a non-JSON body (HTTP {StatusCode}) for {Path}.",
                    (int)response.StatusCode, path);
            }
        }

        return new MaxioResponse((int)response.StatusCode, json, ExtractErrors(json), content);
    }

    private static bool IsRetryableStatus(int statusCode) => statusCode == 429 || statusCode >= 500;

    private static bool IsTransientException(Exception exception, CancellationToken cancellationToken)
        => exception is HttpRequestException
           || exception is TaskCanceledException && !cancellationToken.IsCancellationRequested;

    private static IReadOnlyList<string> ExtractErrors(JsonElement? json)
    {
        var errors = new List<string>();

        if (json is not { } root || root.ValueKind != JsonValueKind.Object)
        {
            return errors;
        }

        if (!root.TryGetProperty("errors", out var errorsElement))
        {
            return errors;
        }

        switch (errorsElement.ValueKind)
        {
            case JsonValueKind.Array:
                foreach (var item in errorsElement.EnumerateArray())
                {
                    errors.Add(item.ValueKind == JsonValueKind.String ? item.GetString()! : item.ToString());
                }
                break;
            case JsonValueKind.Object:
                foreach (var property in errorsElement.EnumerateObject())
                {
                    if (property.Value.ValueKind == JsonValueKind.Array)
                    {
                        errors.AddRange(property.Value.EnumerateArray().Select(value => $"{property.Name}: {value}"));
                    }
                    else
                    {
                        errors.Add($"{property.Name}: {property.Value}");
                    }
                }
                break;
            case JsonValueKind.String:
                errors.Add(errorsElement.GetString()!);
                break;
        }

        return errors;
    }
}
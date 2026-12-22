using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Low-level HTTP client for the Maxio (Chargify-compatible) Billing API.
///
/// Responsibilities:
/// - authentication: HTTP Basic with the API key as the username and "X" as the password;
/// - base address: <see cref="MaxioOptions.ResolveBaseUrl"/> (BaseUrl override, or https://{Subdomain}.chargify.com);
/// - JSON content negotiation and error-payload parsing;
/// - bounded retries of transient network failures (timeouts, socket errors). The JSON payload
///   is reused across retries, so callers can pass a stable "uniqueness_token" and rely on
///   Maxio's duplicate prevention (409) instead of risking duplicate records.
///
/// Maxio allows up to 4 concurrent API calls per site and cuts off requests at 120 seconds;
/// this client keeps a conservative 30 second timeout and never parallelizes on the caller's
/// behalf.
/// </summary>
public sealed class MaxioClient
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);
    private const int MaxTransientRetries = 2;

    /// <summary>Shared JSON options: case-insensitive matching plus lenient timestamp parsing.</summary>
    internal static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new LenientDateTimeOffsetConverter() }
    };

    private readonly HttpClient _httpClient;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioClient> _logger;

    public MaxioClient(HttpClient httpClient, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        _options = options.Value;
        _logger = logger;
        _httpClient = httpClient;

        _options.EnsureConfigured();

        _httpClient.BaseAddress = _options.ResolveBaseUrl();
        _httpClient.Timeout = RequestTimeout;
        _httpClient.DefaultRequestHeaders.Accept.Clear();
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        // Maxio authenticates with HTTP Basic: the API key is the username and "X" is the password.
        var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_options.ApiKey}:X"));
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
    }

    /// <summary>Performs a GET against the Maxio API. Retries transient failures.</summary>
    /// <param name="path">Relative path, e.g. "customers/lookup.json?reference=abc".</param>
    public Task<MaxioHttpResponse> GetAsync(string path, CancellationToken cancellationToken = default)
    {
        return SendWithRetryAsync(
            path,
            cancellationToken,
            ct => _httpClient.GetAsync(path, ct));
    }

    /// <summary>
    /// Performs a POST against the Maxio API with a JSON payload. The payload is serialized once
    /// and reused across retries so that a caller-supplied "uniqueness_token" stays stable.
    /// </summary>
    /// <param name="path">Relative path, e.g. "subscriptions.json".</param>
    public Task<MaxioHttpResponse> PostAsync(string path, object payload, CancellationToken cancellationToken = default)
    {
        var json = JsonSerializer.Serialize(payload, JsonOptions);

        return SendWithRetryAsync(
            path,
            cancellationToken,
            ct => _httpClient.PostAsync(path, new StringContent(json, Encoding.UTF8, "application/json"), ct));
    }

    private async Task<MaxioHttpResponse> SendWithRetryAsync(
        string path,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task<HttpResponseMessage>> send)
    {
        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                using var response = await send(cancellationToken).ConfigureAwait(false);
                return await ReadResponseAsync(response, path).ConfigureAwait(false);
            }
            catch (Exception exception) when (attempt < MaxTransientRetries && IsTransient(exception, cancellationToken))
            {
                var delay = TimeSpan.FromMilliseconds(400 * Math.Pow(2, attempt));
                _logger.LogWarning(exception,
                    "Maxio API call to {Path} failed with a transient error (attempt {Attempt} of {MaxAttempts}). Retrying in {Delay}ms.",
                    path, attempt + 1, MaxTransientRetries + 1, (int)delay.TotalMilliseconds);

                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Timeouts surface as TaskCanceledException; an outer cancellation must never be retried.
    /// </summary>
    private static bool IsTransient(Exception exception, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        return exception is HttpRequestException or TaskCanceledException;
    }

    private async Task<MaxioHttpResponse> ReadResponseAsync(HttpResponseMessage response, string path)
    {
        var raw = await response.Content.ReadAsStringAsync().ConfigureAwait(false);

        JsonElement? body = null;
        var errors = new List<string>();

        if (TryParseJson(raw, out var element))
        {
            body = element;
            CollectErrorMessages(element, errors, depth: 0);
        }
        else if (!string.IsNullOrWhiteSpace(raw))
        {
            errors.Add($"Maxio API returned HTTP {(int)response.StatusCode}: {Truncate(raw, 500)}");
        }

        if (!response.IsSuccessStatusCode && errors.Count == 0)
        {
            errors.Add(string.IsNullOrWhiteSpace(raw)
                ? $"Maxio API returned HTTP {(int)response.StatusCode} with an empty body."
                : $"Maxio API returned HTTP {(int)response.StatusCode} for {path}.");
        }

        return new MaxioHttpResponse((int)response.StatusCode, body, errors);
    }

    private static bool TryParseJson(string raw, out JsonElement element)
    {
        element = default;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(raw);
            element = document.RootElement.Clone();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Extracts error messages from a Maxio error payload. Maxio error shapes vary by endpoint:
    /// {"errors": ["msg"]}, {"errors": {"customer": "msg"}}, or nested combinations of the two.
    /// </summary>
    private static void CollectErrorMessages(JsonElement root, List<string> messages, int depth)
    {
        if (messages.Count >= 10 || depth > 4)
        {
            return;
        }

        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("errors", out var errorsElement))
        {
            CollectFrom(errorsElement, messages, depth + 1);
            return;
        }

        // Some payloads carry a plain string error at the root (or a single "error" property).
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out var errorElement) &&
            errorElement.ValueKind == JsonValueKind.String)
        {
            messages.Add(errorElement.GetString()!);
        }
    }

    private static void CollectFrom(JsonElement element, List<string> messages, int depth)
    {
        if (messages.Count >= 10 || depth > 4)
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
                    CollectFrom(item, messages, depth + 1);
                }

                break;

            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    CollectFrom(property.Value, messages, depth + 1);
                }

                break;

            default:
                messages.Add(element.ToString());
                break;
        }
    }

    private static string Truncate(string value, int maxLength)
        => value.Length <= maxLength ? value : value.Substring(0, maxLength) + "...";
}
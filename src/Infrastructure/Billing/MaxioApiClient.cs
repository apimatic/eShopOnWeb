using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Low-level client for the Maxio (Billing API) REST API.
/// Handles HTTP Basic authentication (API key as username, "X" as password),
/// JSON (de)serialization, 404-as-null reads, and bounded retries for transient
/// failures (HTTP 429 rate limiting, 5xx, and network errors) per the API's
/// error-handling guidance.
/// </summary>
public class MaxioApiClient
{
    private const int MaxAttempts = 3;
    private static readonly TimeSpan[] RetryDelays = { TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2) };
    private static readonly TimeSpan MaxRetryAfterDelay = TimeSpan.FromSeconds(30);

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly IOptions<MaxioOptions> _options;
    private readonly ILogger<MaxioApiClient> _logger;

    public MaxioApiClient(HttpClient httpClient, IOptions<MaxioOptions> options, ILogger<MaxioApiClient> logger)
    {
        _httpClient = httpClient;
        _options = options;
        _logger = logger;
    }

    /// <summary>
    /// GETs a JSON resource. Returns null when the resource does not exist (HTTP 404).
    /// </summary>
    /// <exception cref="MaxioApiException">When the API returns any other error status.</exception>
    public async Task<TResponse?> GetAsync<TResponse>(string relativePath, CancellationToken cancellationToken = default)
        where TResponse : class
    {
        var response = await SendAsync(HttpMethod.Get, relativePath, content: null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, relativePath, cancellationToken);
        return await ReadAsync<TResponse>(response, relativePath, cancellationToken);
    }

    /// <summary>
    /// GETs a JSON list resource. Accepts both the bare-array shape and the
    /// { "items": [ ... ] } envelope shape used across Billing API endpoints.
    /// Returns null when the resource does not exist (HTTP 404).
    /// </summary>
    /// <exception cref="MaxioApiException">When the API returns an error status or an unrecognized list shape.</exception>
    public async Task<List<TItem>?> GetListAsync<TItem>(string relativePath, CancellationToken cancellationToken = default)
        where TItem : class
    {
        var response = await SendAsync(HttpMethod.Get, relativePath, content: null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, relativePath, cancellationToken);

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        var items = new List<TItem>();
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;

            JsonElement arrayElement = root.ValueKind == JsonValueKind.Array
                ? root
                : root.ValueKind == JsonValueKind.Object &&
                  root.TryGetProperty("items", out var itemsProperty) &&
                  itemsProperty.ValueKind == JsonValueKind.Array
                    ? itemsProperty
                    : default;

            if (arrayElement.ValueKind == JsonValueKind.Undefined)
            {
                throw new MaxioApiException(
                    response.StatusCode,
                    relativePath,
                    Array.Empty<string>(),
                    "The billing system returned a list response in an unrecognized shape.");
            }

            foreach (var element in arrayElement.EnumerateArray())
            {
                var item = element.Deserialize<TItem>(SerializerOptions);
                if (item is not null)
                {
                    items.Add(item);
                }
            }
        }
        catch (JsonException ex)
        {
            throw new MaxioApiException(
                response.StatusCode,
                relativePath,
                Array.Empty<string>(),
                "The billing system returned a response that could not be parsed.",
                ex);
        }

        return items;
    }

    /// <summary>
    /// POSTs a JSON body and deserializes the JSON response.
    /// </summary>
    /// <exception cref="MaxioApiException">When the API returns a non-success status.</exception>
    public async Task<TResponse?> PostAsync<TResponse>(string relativePath, object body, CancellationToken cancellationToken = default)
        where TResponse : class
    {
        var json = JsonSerializer.Serialize(body);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        var response = await SendAsync(HttpMethod.Post, relativePath, content, cancellationToken);
        await EnsureSuccessAsync(response, relativePath, cancellationToken);
        return await ReadAsync<TResponse>(response, relativePath, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string relativePath,
        HttpContent? content,
        CancellationToken cancellationToken)
    {
        var options = _options.Value;
        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            throw new MaxioConfigurationException(
                $"{MaxioOptions.SectionName}:ApiKey is not configured.");
        }

        var baseUri = options.ResolveBaseUri();
        // Concatenate (rather than Uri.Combine) so a BaseUrl override that carries a
        // path prefix is preserved.
        var requestUri = new Uri(baseUri.ToString().TrimEnd('/') + "/" + relativePath.TrimStart('/'));

        var request = new HttpRequestMessage(method, requestUri);
        request.Headers.Accept.ParseAdd("application/json");
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.ApiKey}:X"));
        request.Headers.TryAddWithoutValidation("Authorization", $"Basic {credentials}");
        if (content is not null)
        {
            request.Content = content;
        }

        for (var attempt = 1; ; attempt++)
        {
            HttpResponseMessage response;
            try
            {
                response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
            }
            catch (Exception ex) when (attempt < MaxAttempts &&
                                       !cancellationToken.IsCancellationRequested &&
                                       ex is HttpRequestException or TaskCanceledException)
            {
                _logger.LogWarning(ex,
                    "Billing API call {Method} {Path} failed on attempt {Attempt}; retrying.",
                    method.Method, relativePath, attempt);
                await Task.Delay(RetryDelays[attempt - 1], cancellationToken);
                continue;
            }

            var isRateLimited = response.StatusCode == HttpStatusCode.TooManyRequests;
            var isServerError = (int)response.StatusCode >= 500;
            if (attempt < MaxAttempts && (isRateLimited || isServerError))
            {
                var delay = GetRetryDelay(response, attempt);
                _logger.LogWarning(
                    "Billing API call {Method} {Path} returned {StatusCode}; retrying in {Delay}.",
                    method.Method, relativePath, (int)response.StatusCode, delay);
                response.Dispose();
                await Task.Delay(delay, cancellationToken);
                continue;
            }

            return response;
        }
    }

    private static TimeSpan GetRetryDelay(HttpResponseMessage response, int attempt)
    {
        if (response.Headers.RetryAfter?.Delta is { } retryAfter && retryAfter > TimeSpan.Zero)
        {
            return retryAfter < MaxRetryAfterDelay ? retryAfter : MaxRetryAfterDelay;
        }

        return RetryDelays[Math.Min(attempt - 1, RetryDelays.Length - 1)];
    }

    private async Task EnsureSuccessAsync(HttpResponseMessage response, string relativePath, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        var errors = ExtractErrors(body);
        _logger.LogWarning(
            "Billing API call {Method} {Path} returned {StatusCode}: {Errors}",
            response.RequestMessage?.Method.Method, relativePath, (int)response.StatusCode, errors);

        throw new MaxioApiException(response.StatusCode, relativePath, errors);
    }

    private static async Task<TResponse?> ReadAsync<TResponse>(HttpResponseMessage response, string relativePath, CancellationToken cancellationToken)
        where TResponse : class
    {
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<TResponse>(body, SerializerOptions);
        }
        catch (JsonException ex)
        {
            throw new MaxioApiException(
                response.StatusCode,
                relativePath,
                Array.Empty<string>(),
                "The billing system returned a response that could not be parsed.",
                ex);
        }
    }

    /// <summary>
    /// Extracts human-readable error messages from a Maxio error body.
    /// Maxio returns { "errors": [ ... ] } where the array holds strings, or an
    /// object keyed by field name; falls back to the raw body.
    /// </summary>
    private static IReadOnlyList<string> ExtractErrors(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return Array.Empty<string>();
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("errors", out var errors))
            {
                switch (errors.ValueKind)
                {
                    case JsonValueKind.Array:
                        var messages = new List<string>();
                        foreach (var error in errors.EnumerateArray())
                        {
                            messages.Add(error.ValueKind == JsonValueKind.String
                                ? error.GetString() ?? string.Empty
                                : error.ToString());
                        }

                        return messages;

                    case JsonValueKind.Object:
                        var fieldErrors = new List<string>();
                        foreach (var property in errors.EnumerateObject())
                        {
                            fieldErrors.Add(property.Value.ValueKind == JsonValueKind.String
                                ? $"{property.Name}: {property.Value.GetString()}"
                                : $"{property.Name}: {property.Value}");
                        }

                        return fieldErrors;

                    case JsonValueKind.String:
                        return new[] { errors.GetString() ?? string.Empty };
                }
            }
        }
        catch (JsonException)
        {
            // Fall through to the raw body below.
        }

        return new[] { body };
    }
}
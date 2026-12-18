using System;
using System.Collections.Generic;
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

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioApiClient
{
    private const int MaxAttempts = 3;
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(5);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString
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

    public async Task<T> GetAsync<T>(string relativePath, CancellationToken cancellationToken = default)
    {
        var result = await SendAsync<T>(HttpMethod.Get, relativePath, null, cancellationToken).ConfigureAwait(false);
        if (result is null)
        {
            throw new MaxioApiException(HttpStatusCode.BadGateway, string.Empty, Array.Empty<string>(), $"Maxio returned an empty response for GET {relativePath}.");
        }

        return result;
    }

    public async Task<T?> GetOptionalAsync<T>(string relativePath, CancellationToken cancellationToken = default) where T : class
    {
        try
        {
            return await GetAsync<T>(relativePath, cancellationToken).ConfigureAwait(false);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<T> PostAsync<T>(string relativePath, object body, CancellationToken cancellationToken = default)
    {
        var result = await SendAsync<T>(HttpMethod.Post, relativePath, body, cancellationToken).ConfigureAwait(false);
        if (result is null)
        {
            throw new MaxioApiException(HttpStatusCode.BadGateway, string.Empty, Array.Empty<string>(), $"Maxio returned an empty response for POST {relativePath}.");
        }

        return result;
    }

    private async Task<T?> SendAsync<T>(HttpMethod method, string relativePath, object? body, CancellationToken cancellationToken)
    {
        var options = _options.Value;
        options.EnsureValid();

        var uri = BuildUri(options.ResolveBaseUrl(), relativePath);
        var payload = body is null ? null : JsonSerializer.Serialize(body, JsonOptions);
        var authorization = CreateAuthorizationHeader(options.ApiKey);

        for (var attempt = 1; ; attempt++)
        {
            using var request = new HttpRequestMessage(method, uri);
            request.Headers.Authorization = authorization;
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (payload is not null)
            {
                request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
            }

            HttpResponseMessage response;
            try
            {
                response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
            {
                if (attempt >= MaxAttempts)
                {
                    throw new MaxioApiException(HttpStatusCode.BadGateway, string.Empty, Array.Empty<string>(), $"Unable to reach Maxio at {uri}: {ex.Message}");
                }

                _logger.LogWarning(ex, "Maxio request {Method} {Uri} failed on attempt {Attempt}; retrying.", method, uri, attempt);
                await Task.Delay(GetBackoffDelay(attempt), cancellationToken).ConfigureAwait(false);
                continue;
            }

            using (response)
            {
                if (response.IsSuccessStatusCode)
                {
                    if (response.StatusCode == HttpStatusCode.NoContent)
                    {
                        return default;
                    }

                    var responseBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(responseBody))
                    {
                        return default;
                    }

                    return JsonSerializer.Deserialize<T>(responseBody, JsonOptions);
                }

                var errorBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                if (IsTransient(response.StatusCode) && attempt < MaxAttempts)
                {
                    var delay = GetRetryDelay(response, attempt);
                    _logger.LogWarning("Maxio request {Method} {Uri} returned {StatusCode} on attempt {Attempt}; retrying in {Delay}ms.", method, uri, (int)response.StatusCode, attempt, delay.TotalMilliseconds);
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                throw CreateException(response.StatusCode, errorBody);
            }
        }
    }

    private static Uri BuildUri(string baseUrl, string relativePath)
    {
        var combined = baseUrl.TrimEnd('/') + "/" + relativePath.TrimStart('/');
        return new Uri(combined, UriKind.Absolute);
    }

    private static AuthenticationHeaderValue CreateAuthorizationHeader(string apiKey)
    {
        var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{apiKey}:X"));
        return new AuthenticationHeaderValue("Basic", credentials);
    }

    private static bool IsTransient(HttpStatusCode statusCode)
    {
        return statusCode == (HttpStatusCode)429
            || statusCode == HttpStatusCode.InternalServerError
            || statusCode == HttpStatusCode.BadGateway
            || statusCode == HttpStatusCode.ServiceUnavailable
            || statusCode == HttpStatusCode.GatewayTimeout;
    }

    private static TimeSpan GetBackoffDelay(int attempt)
    {
        return TimeSpan.FromMilliseconds(250 * Math.Pow(2, attempt - 1));
    }

    private static TimeSpan GetRetryDelay(HttpResponseMessage response, int attempt)
    {
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter?.Delta is { } delta && delta > TimeSpan.Zero)
        {
            return delta > MaxRetryDelay ? MaxRetryDelay : delta;
        }

        if (retryAfter?.Date is { } date)
        {
            var delay = date - DateTimeOffset.UtcNow;
            if (delay > TimeSpan.Zero)
            {
                return delay > MaxRetryDelay ? MaxRetryDelay : delay;
            }
        }

        return GetBackoffDelay(attempt);
    }

    private static MaxioApiException CreateException(HttpStatusCode statusCode, string responseBody)
    {
        var errors = new List<string>();
        if (!string.IsNullOrWhiteSpace(responseBody))
        {
            try
            {
                using var document = JsonDocument.Parse(responseBody);
                if (document.RootElement.TryGetProperty("errors", out var errorsElement))
                {
                    CollectErrors(errorsElement, errors);
                }
            }
            catch (JsonException)
            {
                // Response body was not JSON; keep the raw body in the exception.
            }
        }

        if (errors.Count == 0)
        {
            errors.Add(string.IsNullOrWhiteSpace(responseBody)
                ? $"Maxio API returned HTTP {(int)statusCode} ({statusCode})."
                : responseBody.Trim());
        }

        var message = $"Maxio API returned HTTP {(int)statusCode} ({statusCode}): {string.Join("; ", errors)}";
        return new MaxioApiException(statusCode, responseBody, errors, message);
    }

    private static void CollectErrors(JsonElement element, List<string> errors)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                var value = element.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    errors.Add(value!);
                }

                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    CollectErrors(item, errors);
                }

                break;
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (property.Value.ValueKind == JsonValueKind.String)
                    {
                        var propertyValue = property.Value.GetString();
                        if (!string.IsNullOrWhiteSpace(propertyValue))
                        {
                            errors.Add($"{property.Name}: {propertyValue}");
                        }
                    }
                    else
                    {
                        CollectErrors(property.Value, errors);
                    }
                }

                break;
        }
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Net.Http;
using Microsoft.Extensions.Logging;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public interface IMaxioApiClient
{
    /// <summary>GET a Billing API resource and deserialize the JSON response.</summary>
    Task<T> GetAsync<T>(string path, CancellationToken cancellationToken);

    /// <summary>
    /// POST a wrapped resource to the Billing API. Callers include a uniqueness_token as a
    /// sibling of the resource root key, as required by Maxio duplicate prevention.
    /// </summary>
    Task<T> PostAsync<T>(string path, object resource, CancellationToken cancellationToken);
}

/// <summary>
/// Thin, server-side-only HTTP client for Maxio Advanced Billing. Direct Basic auth
/// (API key as username, "X" as password) over HTTPS, per the Billing API docs.
/// </summary>
public sealed class MaxioApiClient : IMaxioApiClient
{
    // Maxio limits concurrent requests per subdomain to four.
    private static readonly SemaphoreSlim RequestGate = new(4, 4);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _httpClient;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioApiClient> _logger;
    private readonly string _baseUrl;
    private readonly AuthenticationHeaderValue _authorization;

    public MaxioApiClient(HttpClient httpClient, IOptions<MaxioOptions> options, ILogger<MaxioApiClient> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;
        _baseUrl = _options.ResolveBaseUrl();
        _authorization = new AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_options.ApiKey}:X")));
        _httpClient.Timeout = TimeSpan.FromSeconds(60);
    }

    public Task<T> GetAsync<T>(string path, CancellationToken cancellationToken)
        => SendAsync<T>(HttpMethod.Get, path, body: null, replayable: true, cancellationToken);

    public Task<T> PostAsync<T>(string path, object resource, CancellationToken cancellationToken)
    {
        var body = JsonSerializer.Serialize(resource, JsonOptions);
        return SendAsync<T>(HttpMethod.Post, path, body, replayable: false, cancellationToken);
    }

    private async Task<T> SendAsync<T>(HttpMethod method, string path, string? body, bool replayable, CancellationToken cancellationToken)
    {
        const int maxAttempts = 3;

        for (var attempt = 0; ; attempt++)
        {
            using var request = BuildRequest(method, path, body);

            try
            {
                await RequestGate.WaitAsync(cancellationToken);
                HttpResponseMessage response;
                try
                {
                    response = await _httpClient.SendAsync(request, cancellationToken);
                }
                finally
                {
                    RequestGate.Release();
                }

                using (response)
                {
                    // 429 means the request was refused, not processed; safe to try again.
                    if ((int)response.StatusCode == 429 && attempt < maxAttempts - 1)
                    {
                        var delay = GetRetryDelay(response, attempt);
                        _logger.LogWarning("Maxio rate-limited {Path}; backing off for {Delay}.", path, delay);
                        await Task.Delay(delay, cancellationToken);
                        continue;
                    }

                    var content = await response.Content.ReadAsStringAsync(cancellationToken);

                    if (!response.IsSuccessStatusCode)
                    {
                        var exception = BuildException(response.StatusCode, content, path);
                        _logger.LogWarning(
                            "Maxio {Method} {Path} returned {Status}: {Errors}",
                            method.Method,
                            path,
                            (int)response.StatusCode,
                            string.Join("; ", exception.Errors));
                        throw exception;
                    }

                    return JsonSerializer.Deserialize<T>(content, JsonOptions)
                        ?? throw new InvalidOperationException($"Maxio returned an empty response for '{path}'.");
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !replayable)
            {
                // A timed-out POST may have succeeded upstream. Do not blind-retry; let the
                // caller reconcile against Maxio using its idempotency key.
                throw new MaxioApiException(HttpStatusCode.RequestTimeout, ["Request timed out; outcome unknown."], path);
            }
            catch (HttpRequestException ex) when (!replayable)
            {
                throw new MaxioApiException(HttpStatusCode.BadGateway, [ex.Message], path);
            }
        }
    }

    private HttpRequestMessage BuildRequest(HttpMethod method, string path, string? body)
    {
        var request = new HttpRequestMessage(method, $"{_baseUrl.TrimEnd('/')}/{path.TrimStart('/')}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Authorization = _authorization;

        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        return request;
    }

    private static TimeSpan GetRetryDelay(HttpResponseMessage response, int attempt)
    {
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter?.Delta is { } delta && delta > TimeSpan.Zero)
        {
            return delta < TimeSpan.FromSeconds(30) ? delta : TimeSpan.FromSeconds(30);
        }

        if (retryAfter?.Date is { } date)
        {
            var wait = date - DateTimeOffset.UtcNow;
            if (wait > TimeSpan.Zero)
            {
                return wait < TimeSpan.FromSeconds(30) ? wait : TimeSpan.FromSeconds(30);
            }
        }

        return TimeSpan.FromSeconds(2 * (attempt + 1));
    }

    private static MaxioApiException BuildException(HttpStatusCode statusCode, string content, string path)
    {
        var errors = new List<string>();

        try
        {
            using var document = JsonDocument.Parse(content);
            var root = document.RootElement;

            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("errors", out var errorElement))
                {
                    CollectErrorStrings(errorElement, errors);
                }

                if (errors.Count == 0 && root.TryGetProperty("message", out var message))
                {
                    CollectErrorStrings(message, errors);
                }
            }
            else
            {
                CollectErrorStrings(root, errors);
            }
        }
        catch (JsonException)
        {
            // Non-JSON error body: keep the status code as the useful signal.
        }

        return new MaxioApiException(statusCode, errors, path);
    }

    private static void CollectErrorStrings(JsonElement element, List<string> errors)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                var value = element.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    errors.Add(value);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    CollectErrorStrings(item, errors);
                }
                break;
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    CollectErrorStrings(property.Value, errors);
                }
                break;
        }
    }
}

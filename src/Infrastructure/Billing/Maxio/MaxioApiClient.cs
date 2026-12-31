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
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// HTTP transport for the Maxio Advanced Billing API: base address, Basic auth (API key as user
/// name, "x" as password), JSON, error translation and retries.
/// Only reads are retried; a write that fails in transit is reconciled by the caller instead.
/// </summary>
public class MaxioApiClient
{
    private const int ReadAttempts = 3;
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(5);

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly IOptions<MaxioSettings> _settings;
    private readonly ILogger<MaxioApiClient> _logger;

    public MaxioApiClient(HttpClient httpClient, IOptions<MaxioSettings> settings, ILogger<MaxioApiClient> logger)
    {
        _httpClient = httpClient;
        _settings = settings;
        _logger = logger;
    }

    /// <summary>GET a resource that must exist.</summary>
    public async Task<T> GetAsync<T>(string path, CancellationToken cancellationToken) where T : class =>
        await FindAsync<T>(path, cancellationToken)
        ?? throw new BillingConfigurationException(
            $"Maxio returned 404 for GET {Describe(path)}. Check the Maxio site and product family settings.");

    /// <summary>GET a resource that may not exist; returns null on 404.</summary>
    public async Task<T?> FindAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var response = await SendAsync(HttpMethod.Get, path, null, cancellationToken);
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    return null;
                }

                return await ReadAsync<T>(response, HttpMethod.Get, path, cancellationToken);
            }
            catch (BillingUnavailableException ex) when (attempt < ReadAttempts)
            {
                var delay = ex.RetryAfter ?? TimeSpan.FromMilliseconds(250 * Math.Pow(2, attempt - 1));
                delay = delay > MaxRetryDelay ? MaxRetryDelay : delay;
                _logger.LogWarning("Maxio GET {Path} failed (attempt {Attempt}): {Reason}",
                    Describe(path), attempt, ex.Message);
                await Task.Delay(delay, cancellationToken);
            }
        }
    }

    public async Task<T> PostAsync<T>(string path, object body, CancellationToken cancellationToken) where T : class
    {
        using var response = await SendAsync(HttpMethod.Post, path, body, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            throw new BillingConfigurationException($"Maxio returned 404 for POST {Describe(path)}. Check the Maxio site settings.");
        }

        return await ReadAsync<T>(response, HttpMethod.Post, path, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body,
        CancellationToken cancellationToken)
    {
        var settings = _settings.Value;
        settings.EnsureConfigured();

        // Concatenated rather than resolved against BaseAddress, so any path in Maxio:BaseUrl is kept.
        using var request = new HttpRequestMessage(method, $"{settings.ResolveBaseUrl()}/{path}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{settings.ApiKey}:x")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body, body.GetType(), Json),
                Encoding.UTF8, "application/json");
        }

        try
        {
            return await _httpClient.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            throw new BillingUnavailableException($"Maxio could not be reached ({method} {Describe(path)}).", ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new BillingUnavailableException($"Maxio timed out ({method} {Describe(path)}).", ex);
        }
    }

    private async Task<T> ReadAsync<T>(HttpResponseMessage response, HttpMethod method, string path,
        CancellationToken cancellationToken) where T : class
    {
        var status = (int)response.StatusCode;
        var content = await response.Content.ReadAsStringAsync(cancellationToken);

        if (response.IsSuccessStatusCode)
        {
            try
            {
                return JsonSerializer.Deserialize<T>(content, Json)
                    ?? throw new BillingUnavailableException($"Maxio returned an empty response ({method} {Describe(path)}).");
            }
            catch (JsonException ex)
            {
                throw new BillingUnavailableException($"Maxio returned an unreadable response ({method} {Describe(path)}).", ex);
            }
        }

        _logger.LogWarning("Maxio {Method} {Path} returned {Status}.", method, Describe(path), status);

        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new BillingConfigurationException($"Maxio refused the configured API key (HTTP {status}).");
        }

        if (response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || status >= 500)
        {
            throw new BillingUnavailableException($"Maxio failed with HTTP {status} ({method} {Describe(path)}).",
                retryAfter: response.Headers.RetryAfter?.Delta);
        }

        throw new BillingRejectedException(ParseErrors(content));
    }

    // Error bodies in the spec are {"errors": ["..."]} or, for customers, {"errors": {"customer": "..."}}.
    internal static IReadOnlyList<string> ParseErrors(string content)
    {
        try
        {
            using var document = JsonDocument.Parse(content);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("errors", out var errors))
            {
                return Array.Empty<string>();
            }

            var values = errors.ValueKind switch
            {
                JsonValueKind.Array => errors.EnumerateArray().ToList(),
                JsonValueKind.Object => errors.EnumerateObject().Select(p => p.Value).ToList(),
                _ => new List<JsonElement> { errors }
            };

            return values.Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!).ToList();
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }

    // Query strings carry shopper references (which contain email addresses); keep them out of logs.
    private static string Describe(string path) => path.Split('?')[0];
}

using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// JSON options shared by the Maxio client and service. Maxio uses snake_case keys.
/// </summary>
public static class MaxioJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true
    };
}

/// <summary>
/// Caps concurrent calls per Maxio site. Maxio limits a subdomain to four in-flight calls;
/// exceeding it queues (and eventually throttles) requests.
/// </summary>
public sealed class MaxioConcurrencyHandler : DelegatingHandler
{
    private static readonly SemaphoreSlim Gate = new(4, 4);

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Gate.Release();
        }
    }
}

/// <summary>
/// Thin, typed gateway for the Maxio Billing API. All Maxio-specific wire concerns
/// (authentication, .json paths, duplicate prevention, error decoding) live here.
/// </summary>
public sealed class MaxioBillingClient
{
    private const int MaxAttempts = 3;

    private readonly HttpClient _httpClient;
    private readonly ILogger<MaxioBillingClient> _logger;
    private readonly string _baseAddress;

    public MaxioBillingClient(
        HttpClient httpClient,
        IOptions<MaxioSettings> settings,
        ILogger<MaxioBillingClient> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
        _baseAddress = settings.Value.ApiBaseAddress;
    }

    public async Task<JsonDocument?> GetAsync(string path, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, BuildUri(path));
            using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            if (response.StatusCode == HttpStatusCode.TooManyRequests && attempt < MaxAttempts)
            {
                await PauseAsync(response, attempt, path, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                await ThrowAsync(response, path, cancellationToken).ConfigureAwait(false);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<JsonDocument> PostAsync(
        string path, object payload, string uniquenessToken, CancellationToken cancellationToken)
    {
        // Duplicate prevention tokens belong at the root of the request body, next to
        // the resource root key (e.g. { "subscription": {...}, "uniqueness_token": "..." }).
        var node = JsonSerializer.SerializeToNode(payload, MaxioJson.Options)?.AsObject()
                   ?? throw new InvalidOperationException("A Maxio request payload must serialize to a JSON object.");
        node["uniqueness_token"] = uniquenessToken;

        using var request = new HttpRequestMessage(HttpMethod.Post, BuildUri(path))
        {
            Content = new StringContent(node.ToJsonString(MaxioJson.Options), Encoding.UTF8, "application/json")
        };

        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            await ThrowAsync(response, path, cancellationToken).ConfigureAwait(false);
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private Uri BuildUri(string path)
    {
        // Respect Maxio:BaseUrl verbatim as the base address; only the resource path is appended.
        var basePart = _baseAddress.TrimEnd('/');
        return new Uri($"{basePart}/{path.TrimStart('/')}", UriKind.Absolute);
    }

    private async Task PauseAsync(
        HttpResponseMessage response, int attempt, string path, CancellationToken cancellationToken)
    {
        var delay = TimeSpan.FromSeconds(Math.Min(Math.Pow(2, attempt), 30));
        if (response.Headers.RetryAfter?.Delta is { } retryAfter)
        {
            delay = retryAfter;
        }

        _logger.LogWarning("Maxio throttled {Path}; retrying in {Delay} seconds.", path, delay.TotalSeconds);
        await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
    }

    private async Task ThrowAsync(
        HttpResponseMessage response, string path, CancellationToken cancellationToken)
    {
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var message = MaxioApiException.ReadErrors(body);
        _logger.LogWarning("Maxio {Status} on {Path}: {Message}", (int)response.StatusCode, path, message);
        throw new MaxioApiException(response.StatusCode, message, path);
    }
}

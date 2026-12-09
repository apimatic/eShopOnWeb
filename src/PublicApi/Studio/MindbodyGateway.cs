using System;
using System.Collections.Generic;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The one place that talks to Mindbody: holds the SDK client, keeps a live staff token for as long as the
/// process runs, and turns every SDK failure into a <see cref="StudioException"/>.
/// </summary>
public sealed class MindbodyGateway
{
    private static readonly TimeSpan TokenMargin = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan DefaultTokenLifetime = TimeSpan.FromHours(1);

    private readonly MindbodySettings _settings;
    private readonly ILogger<MindbodyGateway> _logger;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _token;
    private DateTimeOffset _tokenExpires;

    public MindbodyGateway(MindbodyPublicApiClient client, MindbodySettings settings, ILogger<MindbodyGateway> logger)
    {
        Client = client;
        _settings = settings;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client { get; }
    public string SiteId => _settings.SiteId;

    /// <summary>Per-call options for writes: the SDK must not resend a write on its own.</summary>
    public static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    /// <summary>
    /// Runs one SDK call with a live staff token. A 401 means Mindbody did not process the request, so the
    /// token is replaced and the call is sent once more.
    /// </summary>
    public async Task<T> CallAsync<T>(string operation, Func<string, Task<T>> call, CancellationToken ct, bool reissueOn401 = true)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = await GetTokenAsync(attempt > 0, ct);
            try
            {
                return await call(token);
            }
            catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized && attempt == 0 && reissueOn401)
            {
                _logger.LogWarning("Mindbody {Operation} answered 401; replacing the staff token", operation);
                await InvalidateAsync(token);
            }
            catch (SdkException ex)
            {
                throw Translate(operation, ex);
            }
        }
    }

    private async Task InvalidateAsync(string token)
    {
        await _tokenLock.WaitAsync();
        try
        {
            if (_token == token) _token = null;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private async Task<string> GetTokenAsync(bool forceNew, CancellationToken ct)
    {
        if (!forceNew && _token is { } cached && _tokenExpires - DateTimeOffset.UtcNow > TokenMargin)
            return cached;

        await _tokenLock.WaitAsync(ct);
        try
        {
            if (_token is { } t && _tokenExpires - DateTimeOffset.UtcNow > TokenMargin)
                return t;

            try
            {
                var response = await Client.UserToken.IssueToken(new MindbodyPublicApi.Requests.UserToken.IssueTokenRequest
                {
                    SiteId = _settings.SiteId,
                    Body = new MindbodyPublicApi.Models.IssueRequest
                    {
                        Username = _settings.Username,
                        Password = _settings.Password,
                    },
                }, cancellationToken: ct);

                if (string.IsNullOrEmpty(response.AccessToken))
                    throw new StudioException(502, "The studio service did not issue an access token.");

                _token = response.AccessToken;
                _tokenExpires = response.Expires ?? DateTimeOffset.UtcNow + DefaultTokenLifetime;
                _logger.LogInformation("Mindbody staff token issued, valid until {Expires:o}", _tokenExpires);
                return _token;
            }
            catch (SdkException ex)
            {
                // Our credentials are wrong or the service is down: never the caller's fault.
                _logger.LogError(ex, "Mindbody staff token could not be issued");
                throw new StudioException(
                    ex is ApiException { StatusCode: HttpStatusCode.TooManyRequests } ? 503 : 502,
                    "The studio service is not available right now.", ex);
            }
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    /// <summary>The one failure ladder: SDK failure kind to caller-facing status.</summary>
    private StudioException Translate(string operation, SdkException ex)
    {
        switch (ex)
        {
            case SdkTimeoutException:
                _logger.LogWarning(ex, "Mindbody {Operation} timed out", operation);
                return new StudioException(504, "The studio service did not answer in time. Please try again.", ex, outcomeUnknown: true);
            case SdkConnectionException:
                _logger.LogWarning(ex, "Mindbody {Operation} could not reach the studio service", operation);
                return new StudioException(503, "The studio service is not reachable right now. Please try again.", ex, outcomeUnknown: true);
            case AuthSchemeException:
                _logger.LogError(ex, "Mindbody {Operation}: credentials not usable", operation);
                return new StudioException(503, "The studio service is not available right now.", ex);
            case ResponseDeserializationException rde:
                _logger.LogError(ex, "Mindbody {Operation} returned an unreadable body (HTTP {Status})", operation, (int)rde.StatusCode);
                return (int)rde.StatusCode < 300
                    ? new StudioException(502, "The studio service answered in a way that could not be understood.", ex, outcomeUnknown: true)
                    : FromStatus(operation, rde.StatusCode, null, ex);
            case ApiException<RawError> api:
                return FromStatus(operation, api.StatusCode, ReadMessage(api.Error, out var code), ex, code);
            case ApiException api:
                return FromStatus(operation, api.StatusCode, null, ex);
            default:
                _logger.LogError(ex, "Mindbody {Operation} failed", operation);
                return new StudioException(502, "The studio service failed.", ex, outcomeUnknown: true);
        }
    }

    private StudioException FromStatus(string operation, HttpStatusCode status, string? message, Exception ex, string? code = null)
    {
        var s = (int)status;
        _logger.LogWarning("Mindbody {Operation} answered {Status} {Code}: {Message}", operation, s, code, message);
        if (s == 401 || s == 403 || s == 429 || s >= 500)
        {
            // Our credentials, our quota or the provider's fault: not something the caller can fix.
            return new StudioException(s == 429 ? 503 : 502, "The studio service is not available right now.", ex,
                outcomeUnknown: s >= 500);
        }

        var reason = string.IsNullOrWhiteSpace(message) ? "The studio rejected the request." : message!;
        return s switch
        {
            404 => new StudioException(404, reason, ex),
            409 => new StudioException(409, reason, ex),
            _ => new StudioException(422, reason, ex),
        };
    }

    private static string? ReadMessage(RawError raw, out string? code)
    {
        code = null;
        try
        {
            using var doc = JsonDocument.Parse(raw.ReadAsString());
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("Error", out var error) && error.ValueKind == JsonValueKind.Object)
            {
                if (error.TryGetProperty("Code", out var c) && c.ValueKind == JsonValueKind.String) code = c.GetString();
                if (error.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String) return m.GetString();
            }
        }
        catch (JsonException)
        {
        }
        return null;
    }

    /// <summary>Reads every page of an offset/limit list. Stops at <paramref name="maxPages"/> and says so.</summary>
    public static async Task<(List<T> Items, bool Complete)> PageAllAsync<T>(
        Func<int, int, Task<(IReadOnlyList<T>? Items, int? Total)>> fetch, int maxPages)
    {
        const int limit = 100;
        var all = new List<T>();
        var offset = 0;
        for (var page = 0; page < maxPages; page++)
        {
            var (items, total) = await fetch(offset, limit);
            var count = items?.Count ?? 0;
            if (count > 0) all.AddRange(items!);
            offset += count;
            if (count == 0 || (total is { } t && offset >= t) || (total is null && count < limit))
                return (all, true);
        }
        return (all, false);
    }
}

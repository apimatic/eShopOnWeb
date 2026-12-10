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
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public sealed record SiteInfo(TimeZoneInfo Zone)
{
    /// <summary>Mindbody returns site-local wall times; the SDK parses them as UTC, so the clock fields are the wall time.</summary>
    public DateTimeOffset FromWall(DateTimeOffset parsed) => FromWall(parsed.DateTime);

    public DateTimeOffset FromWall(DateTime wall)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        return new DateTimeOffset(wall, Zone.GetUtcOffset(wall));
    }

    public DateTime ToWall(DateTimeOffset instant) => TimeZoneInfo.ConvertTime(instant, Zone).DateTime;

    public DateOnly Today(TimeProvider clock) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), Zone).DateTime);
}

/// <summary>
/// The one place that calls Mindbody: owns the staff token, bounds every call and turns SDK failures into
/// <see cref="StudioException"/>s with a reason. Singleton.
/// </summary>
public sealed class MindbodyGateway
{
    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly TimeProvider _clock;
    private readonly ILogger<MindbodyGateway> _logger;
    private readonly SemaphoreSlim _tokenGate = new(1, 1);
    private readonly SemaphoreSlim _siteGate = new(1, 1);
    private string? _token;
    private DateTimeOffset _tokenExpires;
    private SiteInfo? _site;
    private DateTimeOffset _siteFetched;

    // Total time one studio request may spend talking to Mindbody (all calls of the request share it).
    public static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan TokenSafetyMargin = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan SiteCacheLifetime = TimeSpan.FromHours(6);

    // Writes are never resent by the SDK: the only retry owner is our reconcile logic.
    public static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    public MindbodyGateway(MindbodyPublicApiClient client, MindbodySettings settings, TimeProvider clock, ILogger<MindbodyGateway> logger)
    {
        _client = client;
        _settings = settings;
        _clock = clock;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client => _client;
    public string SiteId => _settings.SiteId;
    public TimeProvider Clock => _clock;

    public CancellationTokenSource Budget(CancellationToken requestAborted)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(RequestBudget);
        return cts;
    }

    /// <summary>A short, fresh budget used to settle the outcome of a write after its connection failed.</summary>
    public static CancellationTokenSource ReconcileBudget() => new(TimeSpan.FromSeconds(10));

    /// <summary>Calls Mindbody with the staff token. A 401 (token no longer valid) re-issues the token once.</summary>
    public async Task<T> StaffAsync<T>(Func<string, Task<T>> call, CancellationToken ct, bool write = false)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = await GetTokenAsync(ct);
            try
            {
                return await call(token);
            }
            catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                // A 401 means the call was not processed: safe to resend with a fresh token, even for a write.
                InvalidateToken(token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw Translate(ex, write);
            }
        }
    }

    /// <summary>Calls Mindbody with no user token (site-level data a shopper may see).</summary>
    public async Task<T> PublicAsync<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw Translate(ex, write: false);
        }
    }

    public async Task<SiteInfo> GetSiteAsync(CancellationToken ct)
    {
        if (_site is not null && _clock.GetUtcNow() - _siteFetched < SiteCacheLifetime)
        {
            return _site;
        }

        await _siteGate.WaitAsync(ct);
        try
        {
            if (_site is not null && _clock.GetUtcNow() - _siteFetched < SiteCacheLifetime)
            {
                return _site;
            }

            // This request record has no SiteId member: the site travels as a header added per call.
            var response = await StaffAsync(token => _client.SiteApi.GetSites(new GetSitesOperationRequest
            {
                RequestSiteIds = [int.Parse(_settings.SiteId)],
                Authorization = token,
            }, new RequestOptions { Headers = [new MindbodyPublicApi.Core.Models.HeaderParam("siteId", _settings.SiteId)] }, ct), ct);

            var tzId = response.Sites is { Count: > 0 } sites ? sites[0].TimeZone : null;
            TimeZoneInfo? zone = null;
            if (!string.IsNullOrWhiteSpace(tzId))
            {
                TimeZoneInfo.TryFindSystemTimeZoneById(tzId, out zone);
            }

            if (zone is null)
            {
                _logger.LogWarning("Mindbody site time zone '{TimeZone}' could not be resolved", tzId);
                throw StudioException.Unavailable("The studio's time zone could not be determined; try again later.");
            }

            _site = new SiteInfo(zone);
            _siteFetched = _clock.GetUtcNow();
            return _site;
        }
        finally
        {
            _siteGate.Release();
        }
    }

    private async Task<string> GetTokenAsync(CancellationToken ct)
    {
        if (_token is { } t && _clock.GetUtcNow() < _tokenExpires - TokenSafetyMargin)
        {
            return t;
        }

        // Single flight: concurrent callers wait for the one refresh.
        await _tokenGate.WaitAsync(ct);
        try
        {
            if (_token is { } t2 && _clock.GetUtcNow() < _tokenExpires - TokenSafetyMargin)
            {
                return t2;
            }

            string? accessToken;
            DateTimeOffset? expires;
            try
            {
                var response = await _client.UserToken.IssueToken(new IssueTokenRequest
                {
                    SiteId = _settings.SiteId,
                    Body = new MindbodyPublicApi.Models.IssueRequest
                    {
                        Username = _settings.Username,
                        Password = _settings.Password,
                    },
                }, NoRetry, ct);
                accessToken = string.IsNullOrWhiteSpace(response.AccessToken) ? null : $"{(string.IsNullOrWhiteSpace(response.TokenType) ? "Bearer" : response.TokenType)} {response.AccessToken}";
                expires = response.Expires;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError("Could not issue the Mindbody staff token: {Error}", ex.GetType().Name);
                throw StudioException.Unavailable("The studio system is temporarily unavailable.", ex);
            }

            if (string.IsNullOrWhiteSpace(accessToken))
            {
                throw StudioException.Unavailable("The studio system is temporarily unavailable.");
            }

            _token = accessToken;
            _tokenExpires = expires ?? _clock.GetUtcNow().AddHours(1);
            _logger.LogInformation("Issued a Mindbody staff token valid until {Expires}", _tokenExpires);
            return accessToken;
        }
        finally
        {
            _tokenGate.Release();
        }
    }

    private void InvalidateToken(string stale)
    {
        if (_token == stale)
        {
            _token = null;
        }
    }

    /// <summary>One mapping from SDK failure to caller-visible outcome, used for every call.</summary>
    public Exception Translate(Exception ex, bool write)
    {
        switch (ex)
        {
            case StudioException studio:
                return studio;

            case ApiException<RawError> api:
                {
                    var (code, message) = ReadError(api.Error);
                    _logger.LogWarning("Mindbody answered {Status} code={Code} for {Method} {Uri}", (int)api.StatusCode, code, api.Method, api.RequestUri?.AbsolutePath);
                    return FromStatus(api.StatusCode, code, message, api);
                }

            case ResponseDeserializationException de:
                _logger.LogWarning("Mindbody answer could not be read: status {Status}, {Target}", (int)de.StatusCode, de.TargetType.Name);
                if ((int)de.StatusCode is >= 200 and < 300)
                {
                    return write
                        ? new MindbodyUnknownOutcomeException("The studio system's answer could not be read; the outcome is not known yet.", de)
                        : StudioException.Unavailable("The studio system returned an unreadable answer.", de);
                }

                return FromStatus(de.StatusCode, null, null, de);

            case ApiException api2:
                return FromStatus(api2.StatusCode, null, null, api2);

            case SdkConnectionException conn:
                // Includes SdkTimeoutException: on a write the request may still have been processed.
                _logger.LogWarning("Mindbody call failed without an answer: {Type}", conn.GetType().Name);
                return write
                    ? new MindbodyUnknownOutcomeException("The studio system did not answer; the outcome is not known yet.", conn)
                    : StudioException.Unavailable("The studio system did not answer in time; try again.", conn);

            case AuthSchemeException auth:
                _logger.LogError("Mindbody credentials are not usable: {Type}", auth.GetType().Name);
                return StudioException.Unavailable("The studio system is temporarily unavailable.", auth);

            default:
                return ex;
        }
    }

    private static Exception FromStatus(HttpStatusCode status, string? code, string? message, Exception inner)
    {
        var s = (int)status;

        // Our own credentials or quota: the caller did nothing wrong and cannot fix it.
        if (s is 401 or 403)
        {
            return new StudioException(HttpStatusCode.BadGateway, "The studio system refused our credentials.", inner);
        }

        if (s == 429)
        {
            return StudioException.Unavailable("The studio system is busy; try again shortly.", inner);
        }

        if (s is >= 400 and < 500)
        {
            var reason = string.IsNullOrWhiteSpace(message) ? $"The studio system refused the request (HTTP {s})." : message!;
            var mapped = status == HttpStatusCode.NotFound ? HttpStatusCode.NotFound : HttpStatusCode.UnprocessableEntity;
            return new MindbodyRefusedException(mapped, code, reason, inner);
        }

        return new StudioException(HttpStatusCode.BadGateway, "The studio system failed to process the request.", inner);
    }

    private static (string? Code, string? Message) ReadError(RawError raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw.ReadAsString());
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("Error", out var err) && err.ValueKind == JsonValueKind.Object)
            {
                var code = err.TryGetProperty("Code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                var msg = err.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                return (code, msg);
            }
        }
        catch (JsonException)
        {
        }

        return (null, null);
    }

    /// <summary>Walks an offset/limit list to the end or to the page cap; reports whether it reached the end.</summary>
    public static async Task<(List<T> Items, bool Complete)> PagesAsync<T>(
        Func<int, int, Task<(IReadOnlyList<T>? Items, int? Total)>> fetch, int maxPages = 20, int pageSize = 100)
    {
        var all = new List<T>();
        for (var page = 0; page < maxPages; page++)
        {
            var (items, total) = await fetch(page * pageSize, pageSize);
            var count = items?.Count ?? 0;
            if (items is not null)
            {
                all.AddRange(items);
            }

            if (count == 0 || count < pageSize || (total.HasValue && (page + 1) * pageSize >= total.Value))
            {
                return (all, true);
            }
        }

        return (all, false);
    }
}

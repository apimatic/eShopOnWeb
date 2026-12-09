using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Errors;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>An error the studio feature reports to the caller with a 4xx (or 5xx for studio outages) and a reason.</summary>
public class StudioException : Exception
{
    public StudioException(int status, string code, string message, bool outcomeUnknown = false, Exception? inner = null)
        : base(message, inner)
    {
        Status = status;
        Code = code;
        OutcomeUnknown = outcomeUnknown;
    }

    public int Status { get; }
    public string Code { get; }

    /// <summary>True when a write may have been applied by Mindbody although we got no usable answer.</summary>
    public bool OutcomeUnknown { get; }
}

/// <summary>
/// Single place that talks to the Mindbody SDK: staff token lifecycle, SDK error translation, paging and the site clock.
/// Registered as a singleton so the staff token and site time zone are shared and refreshed for the process lifetime.
/// </summary>
public class StudioGateway
{
    private static readonly TimeSpan TokenRefreshMargin = TimeSpan.FromHours(1);
    private static readonly TimeSpan SiteZoneLifetime = TimeSpan.FromHours(6);
    public const int MaxPages = 200;
    public const int PageSize = 100;

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly ILogger<StudioGateway> _logger;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _token;
    private DateTimeOffset _tokenExpires;
    private TimeZoneInfo? _siteZone;
    private DateTimeOffset _siteZoneLoaded;

    public StudioGateway(MindbodyPublicApiClient client, MindbodySettings settings, ILogger<StudioGateway> logger,
        TimeProvider? time = null)
    {
        _client = client;
        _settings = settings;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    public MindbodyPublicApiClient Client => _client;
    public string SiteId => _settings.SiteId.Trim();
    public int SiteIdNumber => _settings.SiteIdNumber;

    /// <summary>Runs one SDK call with a valid staff token; reissues the token once when Mindbody rejects it.</summary>
    public async Task<T> CallAsync<T>(Func<string, Task<T>> call, CancellationToken ct)
    {
        var token = await GetTokenAsync(null, ct);
        try
        {
            return await Translate(() => call(token));
        }
        catch (StudioException ex) when (ex.Code == "mindbody_unauthorized")
        {
            token = await GetTokenAsync(token, ct);
            return await Translate(() => call(token));
        }
    }

    private async Task<string> GetTokenAsync(string? rejected, CancellationToken ct)
    {
        var fresh = _token;
        if (fresh != null && rejected == null && _time.GetUtcNow() < _tokenExpires - TokenRefreshMargin)
        {
            return fresh;
        }

        await _tokenLock.WaitAsync(ct);
        try
        {
            // Another caller may already have refreshed it while we waited.
            if (_token != null && _token != rejected && _time.GetUtcNow() < _tokenExpires - TokenRefreshMargin)
            {
                return _token;
            }

            var issued = await Translate(() => _client.UserToken.IssueToken(
                new MindbodyPublicApi.Requests.UserToken.IssueTokenRequest
                {
                    SiteId = SiteId,
                    Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password },
                }, cancellationToken: ct), isTokenIssue: true);

            if (string.IsNullOrEmpty(issued.AccessToken))
            {
                throw new StudioException(503, "studio_unavailable", "The studio system did not issue an access token.");
            }

            _token = issued.AccessToken;
            // If no expiry is stated assume the documented 24 h lifetime.
            _tokenExpires = issued.Expires ?? _time.GetUtcNow().AddHours(24);
            _logger.LogInformation("Mindbody staff token issued, expires {Expires}", _tokenExpires);
            return _token;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private async Task<T> Translate<T>(Func<Task<T>> call, bool isTokenIssue = false)
    {
        try
        {
            return await call();
        }
        catch (ApiException<IssueTokenError> ex)
        {
            _logger.LogError("Mindbody IssueToken refused: HTTP {Status}", (int)ex.StatusCode);
            throw new StudioException(503, "studio_unavailable", "The studio system is unavailable.", inner: ex);
        }
        catch (ResponseDeserializationException ex)
        {
            var ok = (int)ex.StatusCode < 300;
            _logger.LogError(ex, "Mindbody returned an unreadable response, HTTP {Status}", (int)ex.StatusCode);
            throw new StudioException(502, "studio_bad_response", "The studio system returned an unreadable response.",
                outcomeUnknown: ok || (int)ex.StatusCode >= 500, inner: ex);
        }
        catch (ApiException<RawError> ex)
        {
            var status = (int)ex.StatusCode;
            var (code, message) = ReadError(ex.Error);
            _logger.LogWarning("Mindbody call failed: HTTP {Status} code {Code}", status, code);
            if (status == 401 && !isTokenIssue)
            {
                throw new StudioException(502, "mindbody_unauthorized", "The studio system rejected our credentials.", inner: ex);
            }

            if (status is 401 or 403)
            {
                throw new StudioException(502, "studio_unavailable", "The studio system rejected our credentials.", inner: ex);
            }

            if (status == 429)
            {
                throw new StudioException(503, "studio_busy", "The studio system is busy, try again shortly.", true, ex);
            }

            if (status >= 500)
            {
                throw new StudioException(502, "studio_error", "The studio system failed to process the request.", true, ex);
            }

            var mapped = status == 404 ? 404 : status == 400 ? 400 : 409;
            throw new StudioException(mapped, code ?? "studio_rejected", message ?? "The studio rejected the request.", inner: ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError("Mindbody call timed out");
            throw new StudioException(504, "studio_timeout", "The studio system did not answer in time.", true, ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Mindbody unreachable");
            throw new StudioException(502, "studio_unreachable", "The studio system could not be reached.", true, ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Mindbody credentials missing");
            throw new StudioException(503, "studio_unavailable", "The studio integration is not configured.", inner: ex);
        }
    }

    private static (string? Code, string? Message) ReadError(RawError raw)
    {
        try
        {
            var body = raw.ReadAsJson<ApiErrorResponseModel>();
            return (body?.Error?.Code, body?.Error?.Message);
        }
        catch (Exception)
        {
            return (null, null);
        }
    }

    /// <summary>Walks every page of a list; never silently truncates.</summary>
    public async Task<List<T>> PageAll<T>(Func<int, int, Task<(IReadOnlyList<T>? Items, PaginationResponse? Page)>> fetch)
    {
        var all = new List<T>();
        var offset = 0;
        for (var page = 0; page < MaxPages; page++)
        {
            var (items, p) = await fetch(PageSize, offset);
            var count = items?.Count ?? 0;
            if (items != null)
            {
                all.AddRange(items);
            }

            offset += count;
            var total = p?.TotalResults;
            if (count == 0 || (total.HasValue && offset >= total.Value) || (!total.HasValue && count < PageSize))
            {
                return all;
            }
        }

        throw new StudioException(502, "studio_incomplete", "The studio list was too large to read completely.");
    }

    /// <summary>The studio's time zone (site-local times are converted to it).</summary>
    public async Task<TimeZoneInfo> GetSiteZoneAsync(CancellationToken ct)
    {
        if (_siteZone != null && _time.GetUtcNow() - _siteZoneLoaded < SiteZoneLifetime)
        {
            return _siteZone;
        }

        // This request record has no SiteId member, so the site header goes in through the per-call options.
        var response = await CallAsync(token => _client.SiteApi.GetSites(
            new MindbodyPublicApi.Requests.SiteApi.GetSitesOperationRequest
            {
                RequestSiteIds = new[] { SiteIdNumber },
                Authorization = token,
            },
            new MindbodyPublicApi.Core.RequestOptions
            {
                Headers = new[] { new MindbodyPublicApi.Core.Models.HeaderParam("SiteId", SiteId) },
            }, ct), ct);

        var id = response.Sites?.Count > 0 ? response.Sites[0].TimeZone : null;
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new StudioException(503, "site_time_zone_unavailable", "The studio's time zone is not known.");
        }

        try
        {
            _siteZone = TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            throw new StudioException(503, "site_time_zone_unavailable", $"The studio's time zone '{id}' is not supported.");
        }

        _siteZoneLoaded = _time.GetUtcNow();
        return _siteZone;
    }

    public DateTimeOffset UtcNow => _time.GetUtcNow();

    /// <summary>Interprets a wall-clock time (no zone) as site-local and returns it with the site's offset.</summary>
    public static DateTimeOffset FromSiteWallClock(DateTime wall, TimeZoneInfo zone)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wall))
        {
            wall = wall.AddHours(1);
        }

        var offset = zone.IsAmbiguousTime(wall) ? zone.GetAmbiguousTimeOffsets(wall)[0] : zone.GetUtcOffset(wall);
        return new DateTimeOffset(wall, offset);
    }

    public static string Iso(DateTimeOffset value) => value.ToString("yyyy-MM-dd'T'HH:mm:sszzz");
}

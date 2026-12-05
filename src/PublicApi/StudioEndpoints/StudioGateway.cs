using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The one place that talks to Mindbody: holds the staff token (issued again before it expires, so the
/// app keeps working for weeks), the site's time zone, and turns every SDK failure into one of three
/// outcomes: a refusal (4xx with a meaning), an unknown outcome (a write may have landed) or "unavailable".
/// </summary>
public class StudioGateway
{
    private static readonly TimeSpan TokenMargin = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan ZoneRefresh = TimeSpan.FromHours(6);

    private readonly MindbodyPublicApiClient _client;
    private readonly StudioSettings _settings;
    private readonly ILogger<StudioGateway> _logger;
    private readonly TimeProvider _time = TimeProvider.System;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private readonly SemaphoreSlim _zoneLock = new(1, 1);

    private string? _token;
    private DateTimeOffset _tokenExpires;
    private TimeZoneInfo? _zone;
    private DateTimeOffset _zoneLoaded;

    public StudioGateway(MindbodyPublicApiClient client, StudioSettings settings, ILogger<StudioGateway> logger)
    {
        _client = client;
        _settings = settings;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client => _client;
    public string SiteId => _settings.SiteId;
    public TimeSpan Budget => _settings.RequestBudget;
    public DateTimeOffset UtcNow => _time.GetUtcNow();

    /// <summary>Runs <paramref name="op"/> with the staff token; a 401 drops the token and sends once more.</summary>
    public async Task<T> Call<T>(Func<string, Task<T>> op, bool write, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = await GetTokenAsync(ct);
            try
            {
                return await op(token);
            }
            catch (ApiException ex) when ((int)ex.StatusCode == 401 && attempt == 0)
            {
                _logger.LogWarning("Studio token rejected (401); issuing a new one");
                InvalidateToken(token);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw Translate(ex, write);
            }
        }
    }

    public Task<T> Read<T>(Func<string, Task<T>> op, CancellationToken ct) => Call(op, false, ct);
    public Task<T> Write<T>(Func<string, Task<T>> op, CancellationToken ct) => Call(op, true, ct);

    /// <summary>The whole list, page by page, at most <paramref name="maxPages"/> pages; Partial is true when pages remain.</summary>
    public async Task<(List<TItem> Items, bool Partial)> ReadAll<TItem>(
        Func<string, int, int, Task<(IReadOnlyList<TItem>? Items, PaginationResponse? Page)>> page,
        int maxPages, CancellationToken ct)
    {
        const int limit = 100;
        var all = new List<TItem>();
        for (var i = 0; i < maxPages; i++)
        {
            var offset = i * limit;
            var (items, p) = await Call(t => page(t, limit, offset), false, ct);
            var got = items?.Count ?? 0;
            if (got > 0) all.AddRange(items!);
            var total = p?.TotalResults;
            if (got == 0 || (total.HasValue && offset + got >= total.Value) || (!total.HasValue && got < limit))
                return (all, false);
        }
        return (all, true);
    }

    // ---- token -------------------------------------------------------------------------------

    private async Task<string> GetTokenAsync(CancellationToken ct)
    {
        if (_token is { } t && _tokenExpires - _time.GetUtcNow() > TokenMargin) return t;
        await _tokenLock.WaitAsync(ct);
        try
        {
            if (_token is { } t2 && _tokenExpires - _time.GetUtcNow() > TokenMargin) return t2;
            try
            {
                var response = await _client.UserToken.IssueToken(new IssueTokenRequest
                {
                    SiteId = _settings.SiteId,
                    Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password },
                }, cancellationToken: ct);
                if (string.IsNullOrWhiteSpace(response.AccessToken))
                    throw StudioException.Unavailable("The studio did not issue an access token.");
                _token = response.AccessToken;
                _tokenExpires = response.Expires ?? _time.GetUtcNow().AddHours(1);
                _logger.LogInformation("Studio staff token issued (expires {Expires:u})", _tokenExpires);
                return _token;
            }
            catch (OperationCanceledException) { throw; }
            catch (StudioException) { throw; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Studio token could not be issued");
                throw StudioException.Unavailable("The studio is not reachable right now. Try again shortly.", ex);
            }
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private void InvalidateToken(string rejected)
    {
        if (_token == rejected) _token = null;
    }

    // ---- site clock --------------------------------------------------------------------------

    public async Task<TimeZoneInfo> GetSiteZone(CancellationToken ct)
    {
        if (_zone is { } z && _time.GetUtcNow() - _zoneLoaded < ZoneRefresh) return z;
        await _zoneLock.WaitAsync(ct);
        try
        {
            if (_zone is { } z2 && _time.GetUtcNow() - _zoneLoaded < ZoneRefresh) return z2;
            int? siteId = int.TryParse(_settings.SiteId, out var id) ? id : null;
            var sites = await Read(t => _client.SiteApi.GetSites(new GetSitesOperationRequest
            {
                Authorization = t,
                RequestSiteIds = siteId is { } s ? new[] { s } : null,
            }, new MindbodyPublicApi.Core.RequestOptions
            {
                // GetSites has no SiteId member on its request record, yet the studio checks the header against the token.
                Headers = [new MindbodyPublicApi.Core.Models.HeaderParam("SiteId", _settings.SiteId)],
            }, cancellationToken: ct), ct);
            var name = sites.Sites?.FirstOrDefault(x => siteId == null || x.Id == siteId)?.TimeZone;
            if (string.IsNullOrWhiteSpace(name))
                throw StudioException.Unavailable("The studio's time zone is not known.");
            try
            {
                _zone = TimeZoneInfo.FindSystemTimeZoneById(name);
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                throw StudioException.Unavailable("The studio's time zone could not be resolved.", ex);
            }
            _zoneLoaded = _time.GetUtcNow();
            return _zone;
        }
        finally
        {
            _zoneLock.Release();
        }
    }

    /// <summary>Mindbody class and availability times are the site's wall clock without an offset; give them one.</summary>
    public static DateTimeOffset AtSite(DateTimeOffset parsed, TimeZoneInfo zone) => AtSite(parsed.DateTime, zone);

    public static DateTimeOffset AtSite(DateTime wallClock, TimeZoneInfo zone)
    {
        var wall = DateTime.SpecifyKind(wallClock, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wall)) wall = wall.AddHours(1);
        return new DateTimeOffset(wall, zone.GetUtcOffset(wall));
    }

    /// <summary>
    /// A calendar date as the studio reads it: midnight at the site's own offset (an offset of zero would read as the
    /// evening of the day before at the site).
    /// </summary>
    public static DateTimeOffset DateForQuery(DateTime date, TimeZoneInfo zone) => AtSite(date.Date, zone);

    // ---- failures ----------------------------------------------------------------------------

    private Exception Translate(Exception ex, bool write)
    {
        switch (ex)
        {
            case StudioException or StudioRefusalException or StudioUnknownOutcomeException:
                return ex;
            case ResponseDeserializationException rde when (int)rde.StatusCode is >= 200 and < 300:
                _logger.LogError(ex, "Studio answered {Status} with an unreadable body", (int)rde.StatusCode);
                return Unknown(write, "The studio's answer could not be read.", ex);
            case ApiException api:
            {
                var status = (int)api.StatusCode;
                var (message, code) = ReadError(api);
                _logger.LogWarning("Studio answered {Method} {Uri}: {Status} {Code} {Message}", api.Method, api.RequestUri, status, code, message);
                if (status is 401 or 403)
                    return StudioException.Unavailable("The studio rejected this app's credentials.", ex);
                if (status is 408 or 425 or 429 or >= 500)
                    return Unknown(write, "The studio could not be reached. Try again shortly.", ex);
                return new StudioRefusalException(status, message, code, ex);
            }
            case SdkConnectionException:
                _logger.LogWarning(ex, "Studio connection failed");
                return Unknown(write, "The studio could not be reached. Try again shortly.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Studio credentials are not usable");
                return StudioException.Unavailable("The studio credentials are not usable.", ex);
            default:
                _logger.LogError(ex, "Unexpected failure calling the studio");
                return StudioException.Unavailable("The studio request failed.", ex);
        }
    }

    private static Exception Unknown(bool write, string message, Exception inner) =>
        write ? new StudioUnknownOutcomeException(message, inner) : StudioException.Unavailable(message, inner);

    private static (string Message, string? Code) ReadError(ApiException api)
    {
        string? body = null;
        if (api is ApiException<RawError> raw)
        {
            try { body = raw.Error.ReadAsString(); } catch { /* unreadable body */ }
        }
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("Error", out var err) && err.ValueKind == JsonValueKind.Object)
                {
                    var msg = err.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                    var code = err.TryGetProperty("Code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(msg)) return (msg!, code);
                }
            }
            catch (JsonException) { /* not JSON */ }
        }
        return ($"The studio refused the request (HTTP {(int)api.StatusCode}).", null);
    }
}

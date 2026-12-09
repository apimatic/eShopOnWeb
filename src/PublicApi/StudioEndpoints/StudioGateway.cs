using System;
using System.Collections.Generic;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The only place that talks to the Mindbody SDK: staff token lifecycle, call budget, error translation,
/// paging and the site's time zone. Singleton; holds no per-request state.
/// </summary>
public class StudioGateway
{
    public static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(25);
    private const int MaxPages = 100;
    private const int PageSize = 200;
    private static readonly TimeSpan TokenRefreshMargin = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan TimeZoneTtl = TimeSpan.FromHours(1);

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<StudioGateway> _logger;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _token;
    private DateTimeOffset _tokenExpires;

    private readonly SemaphoreSlim _zoneLock = new(1, 1);
    private TimeZoneInfo? _zone;
    private DateTimeOffset _zoneFetched;

    public StudioGateway(MindbodyPublicApiClient client, IOptions<MindbodySettings> settings, TimeProvider time, ILogger<StudioGateway> logger)
    {
        _client = client;
        _settings = settings.Value;
        _time = time;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client => _client;

    public string SiteId => _settings.SiteId!;
    public DateTimeOffset UtcNow => _time.GetUtcNow();

    // ---- token ----------------------------------------------------------------------------------

    private async Task<string> GetTokenAsync(string? rejected, CancellationToken ct)
    {
        await _tokenLock.WaitAsync(ct);
        try
        {
            var now = _time.GetUtcNow();
            if (_token != null && _token != rejected && now < _tokenExpires - TokenRefreshMargin)
            {
                return _token;
            }

            try
            {
                var response = await _client.UserToken.IssueToken(new IssueTokenRequest
                {
                    SiteId = _settings.SiteId!,
                    Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password },
                }, new RequestOptions { MaxRetries = 0 }, ct);

                if (string.IsNullOrWhiteSpace(response.AccessToken))
                {
                    throw new StudioException(503, "The studio rejected our credentials.");
                }

                _token = response.AccessToken;
                _tokenExpires = response.Expires ?? now.AddHours(24);
                return _token;
            }
            catch (ApiException ex)
            {
                _token = null;
                _logger.LogError("Mindbody IssueToken failed with HTTP {Status}", (int)ex.StatusCode);
                throw new StudioException(503, "The studio rejected our credentials.", ex);
            }
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    // ---- calls ----------------------------------------------------------------------------------

    /// <summary>
    /// Runs one SDK call within the request budget with a valid staff token; a rejected token is replaced
    /// and the call repeated once. All SDK failures leave as <see cref="StudioException"/>.
    /// </summary>
    public async Task<T> CallAsync<T>(Func<string, RequestOptions?, CancellationToken, Task<T>> call, bool write, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallBudget);
        var options = write ? new RequestOptions { MaxRetries = 0 } : null;
        string? rejected = null;
        for (var attempt = 0; ; attempt++)
        {
            var token = await GetTokenAsync(rejected, cts.Token);
            try
            {
                return await call(token, options, cts.Token);
            }
            catch (ApiException ex) when (attempt == 0 && (ex.StatusCode == HttpStatusCode.Unauthorized || ex.StatusCode == HttpStatusCode.Forbidden) && !write)
            {
                // the staff token may have been revoked or expired early: replace it once (reads only;
                // a write that was refused is never silently re-sent)
                rejected = token;
            }
            catch (Exception ex) when (ex is not StudioException)
            {
                throw Translate(ex, ct);
            }
        }
    }

    /// <summary>Maps SDK failures to a status and a safe reason. Never leaks SDK type names.</summary>
    public StudioException Translate(Exception ex, CancellationToken callerToken)
    {
        switch (ex)
        {
            case StudioException se:
                return se;
            case OperationCanceledException when callerToken.IsCancellationRequested:
                return new StudioException(499, "The request was cancelled.");
            case OperationCanceledException:
                return new StudioException(504, "The studio did not answer in time.", ex);
            case SdkTimeoutException:
                return new StudioException(504, "The studio did not answer in time.", ex);
            case SdkConnectionException:
                return new StudioException(503, "The studio could not be reached.", ex);
            case AuthSchemeException:
                return new StudioException(503, "The studio rejected our credentials.", ex);
            case ResponseDeserializationException rde:
                _logger.LogError("Mindbody returned an unreadable body, HTTP {Status}", (int)rde.StatusCode);
                return new StudioException(502, "The studio returned a response we could not process.", ex);
            case ApiException<RawError> api:
                return FromApi(api.StatusCode, api.Error, ex);
            case ApiException:
                return new StudioException(502, "The studio returned an unexpected error.", ex);
            default:
                _logger.LogError(ex, "Unexpected error talking to Mindbody");
                return new StudioException(500, "Unexpected error.", ex);
        }
    }

    private StudioException FromApi(HttpStatusCode status, RawError raw, Exception ex)
    {
        string? message = null;
        string? code = null;
        try
        {
            using var doc = JsonDocument.Parse(raw.ReadAsString());
            if (doc.RootElement.TryGetProperty("Error", out var err) && err.ValueKind == JsonValueKind.Object)
            {
                message = err.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                code = err.TryGetProperty("Code", out var c) ? c.ToString() : null;
            }
        }
        catch (Exception)
        {
            // body is not JSON; fall back to the status alone
        }

        _logger.LogWarning("Mindbody refused a call: HTTP {Status}, code {Code}", (int)status, code);
        var reason = string.IsNullOrWhiteSpace(message) ? "The studio could not carry out the request." : message!;
        return (int)status switch
        {
            401 or 403 => new StudioException(503, "The studio rejected our credentials.", ex),
            429 => new StudioException(503, "The studio is busy; try again shortly.", ex),
            404 => new StudioException(404, reason, ex),
            >= 400 and < 500 => new StudioException(409, reason, ex),
            _ => new StudioException(502, "The studio had a problem; try again shortly.", ex),
        };
    }

    // ---- paging ---------------------------------------------------------------------------------

    /// <summary>Reads every page; fails (503) rather than returning a silently incomplete list.</summary>
    public async Task<List<TItem>> ReadAllAsync<TItem>(Func<int, int, Task<(IReadOnlyList<TItem>? Items, int? Total)>> page)
    {
        var all = new List<TItem>();
        for (var p = 0; p < MaxPages; p++)
        {
            var (items, total) = await page(PageSize, p * PageSize);
            var count = items?.Count ?? 0;
            if (items != null)
            {
                all.AddRange(items);
            }

            if (count == 0 || (total.HasValue ? all.Count >= total.Value : count < PageSize))
            {
                return all;
            }
        }

        throw new StudioException(503, "The studio list is too large to read completely.");
    }

    // ---- site time zone -------------------------------------------------------------------------

    public async Task<TimeZoneInfo> GetSiteZoneAsync(CancellationToken ct)
    {
        if (_zone != null && _time.GetUtcNow() - _zoneFetched < TimeZoneTtl)
        {
            return _zone;
        }

        await _zoneLock.WaitAsync(ct);
        try
        {
            if (_zone != null && _time.GetUtcNow() - _zoneFetched < TimeZoneTtl)
            {
                return _zone;
            }

            // GetSites is answered with the API key alone; a staff token is refused (DeniedAccess) for it.
            GetSitesResponse sites;
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(CallBudget);
                sites = await _client.SiteApi.GetSites(new GetSitesOperationRequest
                {
                    RequestSiteIds = new[] { int.Parse(_settings.SiteId!) },
                    Authorization = NoTokenHandler.Sentinel,
                }, null, cts.Token);
            }
            catch (Exception ex) when (ex is not StudioException)
            {
                throw Translate(ex, ct);
            }

            var tz = sites.Sites?.Count > 0 ? sites.Sites[0].TimeZone : null;
            var zone = ResolveZone(tz) ?? throw new StudioException(503, "The studio's time zone could not be determined.");
            _zone = zone;
            _zoneFetched = _time.GetUtcNow();
            return zone;
        }
        finally
        {
            _zoneLock.Release();
        }
    }

    private static TimeZoneInfo? ResolveZone(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        try { return TimeZoneInfo.FindSystemTimeZoneById(id); } catch (Exception) { }
        if (TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out var iana))
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(iana); } catch (Exception) { }
        }

        if (TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out var win))
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(win); } catch (Exception) { }
        }

        return null;
    }

    /// <summary>A real instant, expressed with the site's UTC offset at that instant.</summary>
    public static DateTimeOffset InSite(DateTimeOffset instant, TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(instant, zone);

    /// <summary>Interprets a wall-clock time as site-local and returns the instant carrying the site offset.</summary>
    public static DateTimeOffset FromSiteWallClock(DateTime wall, TimeZoneInfo zone)
    {
        var unspecified = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(unspecified))
        {
            unspecified = unspecified.AddHours(1);
        }

        var offset = zone.IsAmbiguousTime(unspecified) ? zone.GetAmbiguousTimeOffsets(unspecified)[0] : zone.GetUtcOffset(unspecified);
        return new DateTimeOffset(unspecified, offset);
    }
}

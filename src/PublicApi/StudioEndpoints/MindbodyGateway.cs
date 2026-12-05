using System;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Core.Models;
using MindbodyPublicApi.Errors;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The one place that talks to Mindbody: it owns the staff user token (issued from the configured
/// username/password, reissued before it expires, one issue shared by concurrent callers), the site time zone,
/// and the translation of every SDK failure into either a <see cref="StudioException"/> (4xx with a reason)
/// or, for a write, an <see cref="UnknownOutcomeException"/>.
/// </summary>
public sealed class MindbodyGateway
{
    private static readonly TimeSpan TokenSkew = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ZoneTtl = TimeSpan.FromHours(1);

    private readonly MindbodySettings _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<MindbodyGateway> _logger;
    private readonly SemaphoreSlim _tokenGate = new(1, 1);
    private readonly SemaphoreSlim _zoneGate = new(1, 1);
    private string? _token;
    private DateTimeOffset _tokenExpires;
    private TimeZoneInfo? _zone;
    private DateTimeOffset _zoneFetched;

    public MindbodyGateway(MindbodyPublicApiClient client, MindbodySettings settings, ILogger<MindbodyGateway> logger)
    {
        Client = client;
        _settings = settings;
        _logger = logger;
        _time = TimeProvider.System;
    }

    public MindbodyPublicApiClient Client { get; }
    public string SiteId => _settings.SiteId;
    public DateTimeOffset UtcNow => _time.GetUtcNow();

    /// <summary>Retries off: the application owns the resend of every write (claim + re-read).</summary>
    private static readonly RequestOptions WriteOptions = new() { MaxRetries = 0 };

    // ---- token -----------------------------------------------------------------------------------------------

    private async Task<string> GetTokenAsync(string? stale, CancellationToken ct)
    {
        await _tokenGate.WaitAsync(ct);
        try
        {
            var valid = _token is not null && _time.GetUtcNow() < _tokenExpires - TokenSkew && _token != stale;
            if (valid)
            {
                return _token!;
            }

            try
            {
                var issued = await Client.UserToken.IssueToken(new IssueTokenRequest
                {
                    SiteId = _settings.SiteId,
                    Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password },
                }, cancellationToken: ct);

                if (string.IsNullOrWhiteSpace(issued.AccessToken))
                {
                    throw StudioException.Upstream("studio_auth_failed", "The studio system did not issue an access token.");
                }

                _token = issued.AccessToken;
                // Expires is UTC; if the provider omits it assume a short life so we reissue soon.
                _tokenExpires = issued.Expires ?? _time.GetUtcNow().AddMinutes(30);
                return _token;
            }
            catch (ApiException<IssueTokenError> ex)
            {
                _logger.LogError("Mindbody IssueToken refused with HTTP {Status}", (int)ex.StatusCode);
                throw StudioException.Upstream("studio_auth_failed", "The studio system refused the service credentials.", ex);
            }
            catch (Exception ex) when (ex is ResponseDeserializationException or SdkTimeoutException or SdkConnectionException or AuthSchemeException)
            {
                _logger.LogError(ex, "Mindbody IssueToken failed");
                throw StudioException.Upstream("studio_unavailable", "The studio system is not reachable right now.", ex);
            }
        }
        finally
        {
            _tokenGate.Release();
        }
    }

    // ---- calls -----------------------------------------------------------------------------------------------

    /// <summary>A read: failures become a 4xx reason; a refused token is dropped and the call repeated once.</summary>
    public Task<T> ReadAsync<T>(string operation, Func<string, RequestOptions?, Task<T>> call, CancellationToken ct) =>
        InvokeAsync(operation, call, write: false, ct);

    /// <summary>A write: never resent by the SDK; a transport failure surfaces as <see cref="UnknownOutcomeException"/>.</summary>
    public Task<T> WriteAsync<T>(string operation, Func<string, RequestOptions?, Task<T>> call, CancellationToken ct) =>
        InvokeAsync(operation, call, write: true, ct);

    private async Task<T> InvokeAsync<T>(string operation, Func<string, RequestOptions?, Task<T>> call, bool write, CancellationToken ct)
    {
        string? stale = null;
        for (var attempt = 0; ; attempt++)
        {
            var token = await GetTokenAsync(stale, ct);
            try
            {
                return await call(token, write ? WriteOptions : null);
            }
            catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                _logger.LogWarning("Mindbody {Operation} refused the staff token; reissuing once", operation);
                stale = token;
            }
            catch (ApiException<RawError> ex)
            {
                throw Translate(operation, ex);
            }
            catch (ResponseDeserializationException ex)
            {
                _logger.LogError(ex, "Mindbody {Operation}: unreadable response (HTTP {Status})", operation, (int)ex.StatusCode);
                if (!write || (int)ex.StatusCode >= 400)
                {
                    throw StudioException.Upstream("studio_bad_response", "The studio system answered with something we could not read.", ex);
                }
                throw new UnknownOutcomeException(ex);
            }
            catch (Exception ex) when (ex is SdkTimeoutException or SdkConnectionException)
            {
                _logger.LogWarning(ex, "Mindbody {Operation}: no usable answer", operation);
                if (write)
                {
                    throw new UnknownOutcomeException(ex);
                }
                throw StudioException.Upstream("studio_unavailable", "The studio system did not answer in time.", ex);
            }
            catch (AuthSchemeException ex)
            {
                _logger.LogError(ex, "Mindbody {Operation}: credential problem", operation);
                throw StudioException.Upstream("studio_auth_failed", "The studio credentials are missing or were rejected.", ex);
            }
            catch (OperationCanceledException ex) when (write && ct.IsCancellationRequested)
            {
                throw new UnknownOutcomeException(ex);
            }
        }
    }

    private StudioException Translate(string operation, ApiException<RawError> ex)
    {
        string? code = null, message = null;
        try
        {
            var body = ex.Error.ReadAsJson<ApiErrorResponseModel>();
            code = body?.Error?.Code;
            message = body?.Error?.Message;
        }
        catch (Exception)
        {
            message = Truncate(ex.Error.ReadAsString());
        }

        var status = (int)ex.StatusCode;
        _logger.LogWarning("Mindbody {Operation} failed: HTTP {Status} code={Code}", operation, status, code);
        var reason = string.IsNullOrWhiteSpace(message) ? $"The studio system rejected the request ({code ?? status.ToString()})." : message!;
        var errorCode = "studio_" + (string.IsNullOrWhiteSpace(code) ? status.ToString() : code!.ToLowerInvariant());

        // Our credentials, our quota, or the provider failing are not the caller's fault.
        if (status is 401 or 403 or 429 or >= 500)
        {
            return StudioException.Upstream(errorCode, status is 429 ? "The studio system is busy; try again shortly." : reason, ex);
        }
        return StudioException.Unprocessable(errorCode, reason);
    }

    private static string Truncate(string? s) => s is null ? "" : s.Length <= 200 ? s : s[..200];

    // ---- site clock ------------------------------------------------------------------------------------------

    public async Task<TimeZoneInfo> GetZoneAsync(CancellationToken ct)
    {
        if (_zone is not null && _time.GetUtcNow() - _zoneFetched < ZoneTtl)
        {
            return _zone;
        }

        await _zoneGate.WaitAsync(ct);
        try
        {
            if (_zone is not null && _time.GetUtcNow() - _zoneFetched < ZoneTtl)
            {
                return _zone;
            }

            var siteId = int.Parse(_settings.SiteId);
            var response = await ReadAsync("GetSites", (token, _) => Client.SiteApi.GetSites(
                new GetSitesOperationRequest { Authorization = token, RequestSiteIds = [siteId] },
                // GetSites' request record has no SiteId header, yet the API refuses the call without it.
                new RequestOptions { Headers = [new HeaderParam("siteId", _settings.SiteId)] },
                ct), ct);

            var raw = response.Sites?.FirstOrDefault(s => s.Id == siteId)?.TimeZone ?? response.Sites?.FirstOrDefault()?.TimeZone;
            _zone = Resolve(raw);
            _zoneFetched = _time.GetUtcNow();
            return _zone;
        }
        finally
        {
            _zoneGate.Release();
        }
    }

    private TimeZoneInfo Resolve(string? id)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(id);
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                string? other = null;
                if (TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out var win)) other = win;
                else if (TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out var iana)) other = iana;
                if (other is not null)
                {
                    try { return TimeZoneInfo.FindSystemTimeZoneById(other); } catch (Exception) { /* fall through */ }
                }
            }
        }
        _logger.LogError("Mindbody site time zone '{Zone}' could not be resolved", id);
        throw StudioException.Upstream("studio_time_zone", "The studio's time zone could not be determined.");
    }
}

/// <summary>Site-local time helpers. Mindbody sends date-times as site wall-clock with no offset.</summary>
public static class SiteTime
{
    public const string Format = "yyyy-MM-dd'T'HH:mm:sszzz";

    /// <summary>Wall clock of a Mindbody date-time (its clock reading, whatever offset the SDK attached).</summary>
    public static DateTime Wall(DateTimeOffset value) => DateTime.SpecifyKind(value.DateTime, DateTimeKind.Unspecified);

    public static DateTimeOffset AtSite(DateTime wall, TimeZoneInfo zone)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        var offset = zone.IsInvalidTime(wall) ? zone.BaseUtcOffset : zone.GetUtcOffset(wall);
        return new DateTimeOffset(wall, offset);
    }

    public static string Iso(DateTimeOffset value) => value.ToString(Format, CultureInfo.InvariantCulture);

    public static string Iso(DateTime wall, TimeZoneInfo zone) => Iso(AtSite(wall, zone));

    public static DateOnly Today(DateTimeOffset utcNow, TimeZoneInfo zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(utcNow, zone).DateTime);

    /// <summary>The true instant of a site-local midnight (the API converts the Z instants it receives to site time).</summary>
    public static DateTimeOffset MidnightInstant(DateOnly date, TimeZoneInfo zone) =>
        AtSite(date.ToDateTime(TimeOnly.MinValue), zone).ToUniversalTime();
}

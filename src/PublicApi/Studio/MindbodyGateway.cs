using System;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The one place that talks to Mindbody: it owns the staff user token (issued, cached and re-issued before it
/// expires, so the process can run for weeks), the site time zone and the translation of every SDK failure into
/// a <see cref="StudioException"/>.
/// </summary>
public class MindbodyGateway
{
    private static readonly TimeSpan TokenRefreshMargin = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan ZoneTtl = TimeSpan.FromHours(24);

    private readonly MindbodyPublicApiClient _client;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<MindbodyGateway> _logger;

    private readonly SemaphoreSlim _tokenGate = new(1, 1);
    private string? _token;
    private DateTimeOffset _tokenExpires;

    private readonly SemaphoreSlim _zoneGate = new(1, 1);
    private TimeZoneInfo? _zone;
    private DateTimeOffset _zoneFetched;

    public MindbodyGateway(MindbodyPublicApiClient client, IOptionsMonitor<MindbodySettings> settings,
        TimeProvider time, ILogger<MindbodyGateway> logger)
    {
        _client = client;
        _settings = settings;
        _time = time;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client => _client;
    public string SiteId => _settings.CurrentValue.SiteId;
    public TimeProvider Time => _time;

    /// <summary>Runs one Mindbody call with a valid staff token; a rejected token is replaced once.</summary>
    public async Task<T> CallAsync<T>(string operation, Func<string, Task<T>> call, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = await GetTokenAsync(ct);
            try
            {
                return await call(token);
            }
            catch (ApiException ex) when (attempt == 0 && ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                // A rejected call did not execute: drop the token (if nobody replaced it already) and repeat once.
                _logger.LogWarning("Mindbody {Operation} rejected the staff token ({Status}); re-issuing", operation, (int)ex.StatusCode);
                await InvalidateAsync(token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && ex is not StudioException)
            {
                throw Translate(operation, ex);
            }
        }
    }

    private async Task InvalidateAsync(string token)
    {
        await _tokenGate.WaitAsync();
        try { if (_token == token) _token = null; }
        finally { _tokenGate.Release(); }
    }

    private async Task<string> GetTokenAsync(CancellationToken ct)
    {
        var cached = _token;
        if (cached is not null && _tokenExpires - _time.GetUtcNow() > TokenRefreshMargin) return cached;

        await _tokenGate.WaitAsync(ct);
        try
        {
            if (_token is not null && _tokenExpires - _time.GetUtcNow() > TokenRefreshMargin) return _token;
            var s = _settings.CurrentValue;
            try
            {
                var response = await _client.UserToken.IssueToken(new IssueTokenRequest
                {
                    SiteId = s.SiteId,
                    Body = new IssueRequest { Username = s.Username, Password = s.Password },
                }, cancellationToken: ct);
                if (string.IsNullOrEmpty(response.AccessToken))
                    throw new StudioException(502, "The studio system did not issue an access token.");
                _token = response.AccessToken;
                _tokenExpires = response.Expires ?? _time.GetUtcNow().AddHours(1);
                _logger.LogInformation("Mindbody staff token issued, expires {Expires:u}", _tokenExpires);
                return _token;
            }
            catch (Exception ex) when (ex is not OperationCanceledException && ex is not StudioException)
            {
                _token = null;
                var t = Translate("IssueToken", ex);
                // Our own credentials are wrong: that is never the caller's problem.
                throw new StudioException(502, "The studio system is not available.", t.OutcomeUnknown, ex);
            }
        }
        finally { _tokenGate.Release(); }
    }

    /// <summary>The studio's time zone (cached for a day; a stale value is kept when a refresh fails).</summary>
    public async Task<TimeZoneInfo> GetZoneAsync(CancellationToken ct)
    {
        if (_zone is not null && _time.GetUtcNow() - _zoneFetched < ZoneTtl) return _zone;
        await _zoneGate.WaitAsync(ct);
        try
        {
            if (_zone is not null && _time.GetUtcNow() - _zoneFetched < ZoneTtl) return _zone;
            try
            {
                var sites = await CallAsync("GetSites", token => _client.SiteApi.GetSites(new GetSitesOperationRequest
                {
                    RequestSiteIds = new[] { int.Parse(SiteId) },
                    Authorization = token,
                },
                // GetSites has no SiteId member on its request record, yet Mindbody rejects a token without that header.
                new MindbodyPublicApi.Core.RequestOptions
                {
                    Headers = new[] { new MindbodyPublicApi.Core.Models.HeaderParam("SiteId", SiteId) },
                }, ct), ct);
                var id = sites.Sites?.Count > 0 ? sites.Sites[0].TimeZone : null;
                _zone = ResolveZone(id);
                _zoneFetched = _time.GetUtcNow();
            }
            catch (StudioException) when (_zone is not null)
            {
                _logger.LogWarning("Could not refresh the studio time zone; keeping the previous value");
                _zoneFetched = _time.GetUtcNow() - ZoneTtl + TimeSpan.FromMinutes(5);
            }
            return _zone!;
        }
        finally { _zoneGate.Release(); }
    }

    private static TimeZoneInfo ResolveZone(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new StudioException(502, "The studio's time zone is unknown.");
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch (Exception) when (TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out _))
        {
            TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out var iana);
            return TimeZoneInfo.FindSystemTimeZoneById(iana!);
        }
        catch (Exception)
        {
            throw new StudioException(502, "The studio's time zone is not recognised.");
        }
    }

    /// <summary>Maps any SDK failure to a caller-safe <see cref="StudioException"/>. Never leaks SDK type names.</summary>
    public StudioException Translate(string operation, Exception ex)
    {
        switch (ex)
        {
            case ApiException api:
            {
                var status = (int)api.StatusCode;
                var (code, reason) = ReadError(api);
                _logger.LogWarning("Mindbody {Operation} failed: HTTP {Status} code={Code}", operation, status, code);
                if (status is 401 or 403)
                    return new StudioException(502, "The studio system is not available.", false, ex);
                if (status == 429)
                    return new StudioException(503, "The studio system is busy, try again shortly.", false, ex);
                if (status >= 400 && status < 500)
                    return new StudioException(status == 404 ? 404 : 422,
                        string.IsNullOrWhiteSpace(reason) ? "The studio system refused the request." : reason!, false, ex);
                return new StudioException(502, "The studio system is not available.", true, ex);
            }
            case SdkTimeoutException:
                _logger.LogWarning("Mindbody {Operation} timed out", operation);
                return new StudioException(504, "The studio system did not answer in time.", true, ex);
            case SdkConnectionException:
                _logger.LogWarning("Mindbody {Operation} connection failure", operation);
                return new StudioException(502, "The studio system could not be reached.", true, ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Mindbody {Operation} credentials are not usable", operation);
                return new StudioException(502, "The studio system is not available.", false, ex);
            default:
                _logger.LogError(ex, "Mindbody {Operation} failed unexpectedly", operation);
                return new StudioException(502, "The studio system is not available.", true, ex);
        }
    }

    private static (string? Code, string? Reason) ReadError(ApiException api)
    {
        if (api is ApiException<MindbodyPublicApi.Core.ErrorResponse.RawError> raw)
        {
            try
            {
                using var doc = JsonDocument.Parse(raw.Error.ReadAsString());
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("Error", out var e) && e.ValueKind == JsonValueKind.Object)
                {
                    var code = e.TryGetProperty("Code", out var c) ? c.ToString() : null;
                    var msg = e.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                    return (code, msg);
                }
            }
            catch (Exception) { /* not JSON: fall through */ }
        }
        return (null, null);
    }
}

using System;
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

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The one place that talks to Mindbody: owns the SDK client, the staff user token (issued, cached, re-issued before
/// it expires and once on a 401/403 - the app runs for weeks) and the translation of SDK failures into
/// <see cref="StudioException"/>s with a caller-safe reason.
/// </summary>
public class MindbodyGateway
{
    private static readonly TimeSpan TokenSafetyMargin = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan TokenMaxAge = TimeSpan.FromHours(12);

    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _token;
    private DateTimeOffset _tokenExpiresAt = DateTimeOffset.MinValue;

    private readonly SemaphoreSlim _siteLock = new(1, 1);
    private TimeZoneInfo? _siteZone;
    private DateTimeOffset _siteZoneLoadedAt = DateTimeOffset.MinValue;

    private readonly MindbodySettings _settings;
    private readonly ILogger<MindbodyGateway> _logger;

    public MindbodyPublicApiClient Client { get; }
    public string SiteId => _settings.SiteId!;

    public MindbodyGateway(MindbodyPublicApiClient client, IOptions<MindbodySettings> settings, ILogger<MindbodyGateway> logger)
    {
        Client = client;
        _settings = settings.Value;
        _logger = logger;
    }

    /// <summary>Options for a write: the app, not the SDK, owns write retries.</summary>
    public static RequestOptions NoRetry { get; } = new() { MaxRetries = 0 };

    public async Task<string> GetStaffTokenAsync(CancellationToken ct, bool forceRefresh = false, string? rejectedToken = null)
    {
        await _tokenLock.WaitAsync(ct);
        try
        {
            var now = DateTimeOffset.UtcNow;
            var fresh = _token != null && now < _tokenExpiresAt - TokenSafetyMargin;
            if (fresh && !forceRefresh && (rejectedToken == null || rejectedToken != _token))
                return _token!;

            IssueResponse response;
            try
            {
                response = await Client.UserToken.IssueToken(new IssueTokenRequest
                {
                    SiteId = _settings.SiteId!,
                    Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password },
                }, null, ct);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                throw Translate(ex, "issuing the studio staff token");
            }

            if (string.IsNullOrWhiteSpace(response.AccessToken))
                throw new StudioException(503, "The studio did not issue a staff token.");

            var lifetime = response.Expires.HasValue ? response.Expires.Value - now : TimeSpan.FromHours(1);
            if (lifetime > TokenMaxAge) lifetime = TokenMaxAge;
            _token = response.AccessToken;
            _tokenExpiresAt = now + lifetime;
            _logger.LogInformation("Studio staff token issued; valid for {Minutes} minutes", (int)lifetime.TotalMinutes);
            return _token;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    /// <summary>Runs a call that needs the staff token; one re-issue and retry if the token is refused.</summary>
    public async Task<T> WithStaffToken<T>(Func<string, Task<T>> call, CancellationToken ct, string what)
    {
        var token = await GetStaffTokenAsync(ct);
        try
        {
            return await call(token);
        }
        catch (ApiException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            _logger.LogWarning("Studio refused the staff token during {What} ({Status}); re-issuing once", what, (int)ex.StatusCode);
            var fresh = await GetStaffTokenAsync(ct, forceRefresh: true, rejectedToken: token);
            try
            {
                return await call(fresh);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex2) when (ex2 is not StudioException)
            {
                throw Translate(ex2, what);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is not StudioException)
        {
            throw Translate(ex, what);
        }
    }

    /// <summary>Runs a call that needs no user token (public reads).</summary>
    public async Task<T> Read<T>(Func<Task<T>> call, string what)
    {
        try
        {
            return await call();
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is not StudioException)
        {
            throw Translate(ex, what);
        }
    }

    /// <summary>Turns an SDK failure into a StudioException with a caller-safe reason. Connection failures are "unknown outcome" so writes can settle them.</summary>
    public StudioException Translate(Exception ex, string what)
    {
        switch (ex)
        {
            case ApiException<RawError> api:
            {
                var (code, message) = ReadProviderError(api.Error);
                _logger.LogWarning("Studio refused {What}: HTTP {Status} {Code}", what, (int)api.StatusCode, code);
                return FromStatus(api.StatusCode, message, ex);
            }
            case ApiException api when api is not ResponseDeserializationException:
            {
                // A typed (Case A) error body: only IssueToken has one.
                _logger.LogWarning("Studio refused {What}: HTTP {Status}", what, (int)api.StatusCode);
                return FromStatus(api.StatusCode, "The studio could not carry out the request.", ex);
            }
            case ResponseDeserializationException rde:
                _logger.LogError(ex, "Studio answered {What} with HTTP {Status} but the body could not be processed", what, (int)rde.StatusCode);
                // An unreadable success body leaves the outcome unknown; an unreadable error body is a refusal.
                if ((int)rde.StatusCode is >= 200 and < 300)
                    return new StudioUnknownOutcomeException("The studio answered with something we could not process.", ex);
                return FromStatus(rde.StatusCode, "The studio could not carry out the request.", ex);
            case SdkConnectionException:
                _logger.LogWarning(ex, "Studio unreachable or silent during {What}", what);
                return new StudioUnknownOutcomeException("The studio did not answer in time.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Studio credentials missing or unusable during {What}", what);
                return new StudioException(503, "The studio is not available right now.", ex);
            default:
                _logger.LogError(ex, "Unexpected failure during {What}", what);
                return new StudioException(503, "The studio is not available right now.", ex);
        }
    }

    private static StudioException FromStatus(HttpStatusCode status, string message, Exception inner)
    {
        var code = (int)status;
        // Our credentials / quota / the provider's own faults are not the caller's to fix.
        if (code is 401 or 403) return new StudioException(503, "The studio is not available right now.", inner);
        if (code == 429) return new StudioException(503, "The studio is busy; try again shortly.", inner);
        if (code >= 400 && code < 500) return new StudioException(422, message, inner);
        return new StudioException(503, "The studio is not available right now.", inner);
    }

    public static (string? Code, string Message) ReadProviderError(RawError raw)
    {
        try
        {
            var text = raw.ReadAsString();
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("Error", out var err) && err.ValueKind == JsonValueKind.Object)
            {
                var code = err.TryGetProperty("Code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                var msg = err.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                return (code, string.IsNullOrWhiteSpace(msg) ? "The studio could not carry out the request." : msg!);
            }
        }
        catch (Exception) { /* not JSON, or not the expected shape */ }
        return (null, "The studio could not carry out the request.");
    }

    public async Task<TimeZoneInfo> GetSiteZoneAsync(CancellationToken ct)
    {
        if (_siteZone != null && DateTimeOffset.UtcNow - _siteZoneLoadedAt < TimeSpan.FromHours(6)) return _siteZone;
        await _siteLock.WaitAsync(ct);
        try
        {
            if (_siteZone != null && DateTimeOffset.UtcNow - _siteZoneLoadedAt < TimeSpan.FromHours(6)) return _siteZone;
            var sites = await WithStaffToken(t => Client.SiteApi.GetSites(new GetSitesOperationRequest
            {
                SiteId = _settings.SiteId!,
                Authorization = t,
                RequestSiteIds = int.TryParse(_settings.SiteId, out var sid) ? new[] { sid } : null,
            }, null, ct), ct, "reading the studio's time zone");
            var tzName = sites.Sites?.Count > 0 ? sites.Sites[0].TimeZone : null;
            if (string.IsNullOrWhiteSpace(tzName))
                throw new StudioException(503, "The studio's time zone is not available.");
            try
            {
                _siteZone = TimeZoneInfo.FindSystemTimeZoneById(tzName);
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                _logger.LogError(ex, "Unknown studio time zone {TimeZone}", tzName);
                throw new StudioException(503, "The studio's time zone is not available.", ex);
            }
            _siteZoneLoadedAt = DateTimeOffset.UtcNow;
            return _siteZone;
        }
        finally
        {
            _siteLock.Release();
        }
    }
}

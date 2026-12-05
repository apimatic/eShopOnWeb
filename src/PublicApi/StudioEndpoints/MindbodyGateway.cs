using System;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The single place the application talks to Mindbody through the SDK. Owns the staff token,
/// the per-request time budget, the translation of provider failures into caller-facing
/// statuses, and the studio's time zone.
/// </summary>
public class MindbodyGateway
{
    /// <summary>Total time one API request may spend (token, every paged read, the write, any claim wait).</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(40);

    private readonly MindbodyPublicApiClient _client;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly ILogger<MindbodyGateway> _logger;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private readonly SemaphoreSlim _zoneLock = new(1, 1);
    private string? _token;
    private DateTimeOffset _tokenExpires = DateTimeOffset.MinValue;
    private TimeZoneInfo? _zone;
    private DateTimeOffset _zoneLoaded = DateTimeOffset.MinValue;

    public MindbodyGateway(MindbodyPublicApiClient client, IOptionsMonitor<MindbodySettings> settings, ILogger<MindbodyGateway> logger)
    {
        _client = client;
        _settings = settings;
        _logger = logger;
    }

    public string SiteId => _settings.CurrentValue.SiteId!;
    public MindbodyPublicApiClient Client => _client;

    /// <summary>Runs <paramref name="work"/> under the request budget, linked to the caller's own cancellation.</summary>
    public async Task<T> WithBudget<T>(Func<CancellationToken, Task<T>> work, CancellationToken callerToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        cts.CancelAfter(Budget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
        {
            throw new StudioException(504, "The studio did not answer in time. Please try again.");
        }
    }

    /// <summary>
    /// Calls Mindbody with the staff token. A 401/403 means our token is stale: discard it, issue a new one
    /// and repeat once (the provider refused before doing anything). Failures are NOT translated here so
    /// that a write can tell an unknown outcome from a refusal; use <see cref="Translate"/> at the boundary.
    /// </summary>
    public async Task<T> Call<T>(Func<string, CancellationToken, Task<T>> call, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = await GetTokenAsync(ct);
            try
            {
                return await call(token, ct);
            }
            catch (ApiException ex) when (attempt == 0 && (ex.StatusCode == HttpStatusCode.Unauthorized || ex.StatusCode == HttpStatusCode.Forbidden) && IsStaleToken(ex))
            {
                _logger.LogWarning("Mindbody refused the staff token ({Status}); issuing a new one.", (int)ex.StatusCode);
                Invalidate(token);
            }
        }
    }

    private static bool IsStaleToken(ApiException ex) =>
        ex.StatusCode == HttpStatusCode.Unauthorized ||
        (ex is ApiException<RawError> raw && ReadReason(raw.Error).Contains("token", StringComparison.OrdinalIgnoreCase));

    private void Invalidate(string token)
    {
        if (_token == token) _tokenExpires = DateTimeOffset.MinValue;
    }

    public async Task<string> GetTokenAsync(CancellationToken ct)
    {
        if (_token is not null && DateTimeOffset.UtcNow < _tokenExpires) return _token;
        await _tokenLock.WaitAsync(ct);
        try
        {
            if (_token is not null && DateTimeOffset.UtcNow < _tokenExpires) return _token;
            var s = _settings.CurrentValue;
            try
            {
                var resp = await _client.UserToken.IssueToken(new MindbodyPublicApi.Requests.UserToken.IssueTokenRequest
                {
                    SiteId = s.SiteId!,
                    Body = new MindbodyPublicApi.Models.IssueRequest { Username = s.Username, Password = s.Password },
                }, cancellationToken: ct);
                if (string.IsNullOrEmpty(resp.AccessToken))
                    throw new StudioException(503, "The studio integration is unavailable.");
                // Renew five minutes before the provider's own expiry (the lifetime is 24 hours).
                var expires = resp.Expires ?? DateTimeOffset.UtcNow.AddHours(1);
                _token = resp.AccessToken;
                _tokenExpires = expires.AddMinutes(-5);
                _logger.LogInformation("Issued a Mindbody staff token valid until {Expires}.", expires);
                return _token;
            }
            catch (StudioException) { throw; }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Could not issue a Mindbody staff token.");
                throw new StudioException(503, "The studio integration is unavailable.", ex);
            }
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    /// <summary>Turns any SDK failure into a StudioException (4xx only when the caller's request was refused).</summary>
    public StudioException Translate(Exception ex)
    {
        switch (ex)
        {
            case StudioException se:
                return se;
            case ApiException<RawError> api:
                return FromStatus(api.StatusCode, ReadReason(api.Error), ex);
            case ResponseDeserializationException de:
                _logger.LogError(ex, "Mindbody returned an unreadable body ({Status}).", (int)de.StatusCode);
                return (int)de.StatusCode is >= 200 and < 300
                    ? new StudioException(502, "The studio returned a response we could not process.", ex)
                    : FromStatus(de.StatusCode, "The studio rejected the request.", ex);
            case ApiException other:
                return FromStatus(other.StatusCode, "The studio rejected the request.", ex);
            case SdkTimeoutException:
                return new StudioException(504, "The studio did not answer in time. Please try again.", ex);
            case SdkConnectionException:
                return new StudioException(503, "The studio is unreachable. Please try again.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Mindbody credentials are missing or were refused.");
                return new StudioException(503, "The studio integration is unavailable.", ex);
            default:
                _logger.LogError(ex, "Unexpected error talking to the studio.");
                return new StudioException(500, "Unexpected error talking to the studio.", ex);
        }
    }

    private StudioException FromStatus(HttpStatusCode status, string reason, Exception ex)
    {
        var code = (int)status;
        _logger.LogWarning("Mindbody answered {Status}: {Reason}", code, reason);
        if (code is 401 or 403) return new StudioException(502, "The studio integration is not authorised.", ex);
        if (code == 429) return new StudioException(503, "The studio is busy. Please try again.", ex);
        if (code >= 500) return new StudioException(502, "The studio had a problem. Please try again.", ex);
        // The booking itself conflicts with the studio's state (taken, full, unavailable): a conflict, not a malformed request.
        if (code == 400 && (reason.Contains("already booked", StringComparison.OrdinalIgnoreCase) ||
                            reason.Contains("not available", StringComparison.OrdinalIgnoreCase) ||
                            reason.Contains("full", StringComparison.OrdinalIgnoreCase)))
            return new StudioException(409, reason, ex);
        return new StudioException(code is 404 or 409 or 422 ? code : 400, reason, ex);
    }

    public static string ReadReason(RawError error)
    {
        try
        {
            var text = error.ReadAsString();
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("Error", out var e) && e.ValueKind == JsonValueKind.Object &&
                e.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String)
                return m.GetString() ?? "The studio rejected the request.";
        }
        catch (JsonException) { }
        return "The studio rejected the request.";
    }

    /// <summary>True when the failure leaves a write's outcome unknown (the provider may have acted).</summary>
    public static bool IsUnknownOutcome(Exception ex) =>
        ex is SdkConnectionException or OperationCanceledException ||
        (ex is ApiException a && (int)a.StatusCode >= 500) ||
        (ex is ResponseDeserializationException d && (int)d.StatusCode is >= 200 and < 300);

    // ---------------------------------------------------------------- site time zone / time handling

    public async Task<TimeZoneInfo> GetZoneAsync(CancellationToken ct)
    {
        if (_zone is not null && DateTimeOffset.UtcNow - _zoneLoaded < TimeSpan.FromHours(6)) return _zone;
        await _zoneLock.WaitAsync(ct);
        try
        {
            if (_zone is not null && DateTimeOffset.UtcNow - _zoneLoaded < TimeSpan.FromHours(6)) return _zone;
            // GetSites has no SiteId member on its request record, yet the staff token is checked against the site
            // header: send our site on this call's own headers.
            var siteHeader = new MindbodyPublicApi.Core.RequestOptions
            {
                Headers = new[] { new MindbodyPublicApi.Core.Models.HeaderParam("SiteId", SiteId) },
            };
            var resp = await Call((token, c) => _client.SiteApi.GetSites(new MindbodyPublicApi.Requests.SiteApi.GetSitesOperationRequest
            {
                Authorization = token,
                RequestSiteIds = new[] { int.Parse(SiteId) },
            }, siteHeader, c), ct);
            var id = resp.Sites is { Count: > 0 } ? resp.Sites[0].TimeZone : null;
            if (string.IsNullOrWhiteSpace(id))
                throw new StudioException(502, "The studio did not report its time zone.");
            try { _zone = TimeZoneInfo.FindSystemTimeZoneById(id); }
            catch (TimeZoneNotFoundException ex)
            {
                _logger.LogError(ex, "Unknown studio time zone {Zone}", id);
                throw new StudioException(502, "The studio time zone is not supported.", ex);
            }
            _zoneLoaded = DateTimeOffset.UtcNow;
            return _zone;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw Translate(ex);
        }
        finally
        {
            _zoneLock.Release();
        }
    }

    /// <summary>
    /// Mindbody sends class and availability times as site-local wall-clock values with no offset
    /// (verified against the sandbox). The SDK reads those into a DateTimeOffset using the host's offset, so
    /// only the wall-clock part is meaningful: re-attach the studio's own offset for that date.
    /// </summary>
    public static DateTimeOffset FromSiteLocal(DateTimeOffset providerValue, TimeZoneInfo zone) =>
        FromSiteLocal(providerValue.DateTime, zone);

    public static DateTimeOffset FromSiteLocal(DateTime wallClock, TimeZoneInfo zone)
    {
        var unspecified = DateTime.SpecifyKind(wallClock, DateTimeKind.Unspecified);
        var offset = zone.IsInvalidTime(unspecified) ? zone.BaseUtcOffset : zone.GetUtcOffset(unspecified);
        return new DateTimeOffset(unspecified, offset);
    }

    /// <summary>The caller's instant expressed as site-local wall-clock.</summary>
    public static DateTime ToSiteWallClock(DateTimeOffset instant, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(instant, zone).DateTime;

    /// <summary>
    /// A calendar date sent to the provider. The SDK writes a DateTimeOffset with its offset and the provider converts it
    /// to site time, so midnight UTC would land on the previous day (verified against the sandbox): noon UTC keeps the
    /// date for any studio within twelve hours of UTC.
    /// </summary>
    public static DateTimeOffset DateParam(DateOnly date) =>
        new(date.Year, date.Month, date.Day, 12, 0, 0, TimeSpan.Zero);

    public static DateOnly Today(TimeZoneInfo zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime);
}

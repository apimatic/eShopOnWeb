using System;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Core.Models;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The one place the Mindbody SDK is called from. It adds the site id and the staff token to every
/// call, bounds each call with one total budget, and turns every SDK failure into a
/// <see cref="StudioException"/> with a caller-safe reason.
/// </summary>
public sealed class StudioGateway
{
    /// <summary>The longest a request may wait on the studio, retries and token issue included.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan ZoneLifetime = TimeSpan.FromHours(6);

    private readonly MindbodyPublicApiClient _client;
    private readonly StaffTokenProvider _tokens;
    private readonly MindbodySettings _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<StudioGateway> _logger;
    private readonly SemaphoreSlim _zoneGate = new(1, 1);
    private TimeZoneInfo? _zone;
    private DateTimeOffset _zoneLoaded;

    public StudioGateway(MindbodyPublicApiClient client, StaffTokenProvider tokens, MindbodySettings settings,
        TimeProvider time, ILogger<StudioGateway> logger)
    {
        _client = client;
        _tokens = tokens;
        _settings = settings;
        _time = time;
        _logger = logger;
    }

    public TimeProvider Time => _time;

    /// <summary>
    /// Runs one studio call. <paramref name="write"/> marks calls that change studio data: when their
    /// connection fails the outcome is unknown and <see cref="StudioUnknownOutcomeException"/> is thrown so
    /// the caller can settle it. Reads pass the request's token; writes should pass
    /// <see cref="CancellationToken.None"/> so a caller that gives up does not abandon a half-sent write.
    /// </summary>
    public async Task<T> CallAsync<T>(string operation, bool write, CancellationToken ct,
        Func<MindbodyPublicApiClient, string, string, CancellationToken, Task<T>> call)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(Budget);
        var started = _time.GetTimestamp();

        for (var attempt = 0; ; attempt++)
        {
            var token = await TokenAsync(budget.Token, ct);
            try
            {
                var result = await call(_client, _settings.SiteId, token, budget.Token);
                _logger.LogInformation("Studio {Operation} ok in {Ms} ms", operation,
                    (long)_time.GetElapsedTime(started).TotalMilliseconds);
                return result;
            }
            catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                // Our token was refused, so nothing was done: take a new one and send the call once more.
                _tokens.Invalidate(token);
                _logger.LogWarning("Studio {Operation} refused the staff token; issuing a new one", operation);
            }
            catch (ApiException<RawError> ex)
            {
                throw Refused(operation, ex.StatusCode, ex.Error.ReadAsString(), ex);
            }
            catch (ResponseDeserializationException ex)
            {
                var status = (int)ex.StatusCode;
                if (status is >= 200 and < 300)
                {
                    _logger.LogError(ex, "Studio {Operation} returned a body that could not be read", operation);
                    throw write
                        ? new StudioUnknownOutcomeException("The studio's answer could not be read.", ex)
                        : new StudioException(502, "The studio's answer could not be read.", "Unreadable", ex);
                }
                throw Refused(operation, ex.StatusCode, null, ex);
            }
            catch (SdkConnectionException ex)
            {
                _logger.LogError(ex, "Studio {Operation} could not be completed ({Kind})", operation, ex.GetType().Name);
                throw write
                    ? new StudioUnknownOutcomeException("The studio did not answer in time.", ex)
                    : new StudioException(504, "The studio did not answer in time.", "Timeout", ex);
            }
            catch (AuthSchemeException ex)
            {
                _logger.LogError(ex, "Studio {Operation} could not authenticate", operation);
                throw new StudioException(502, "The studio is unavailable right now.", "AuthFailed", ex);
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogError("Studio {Operation} exceeded its {Budget} s budget", operation, Budget.TotalSeconds);
                throw write
                    ? new StudioUnknownOutcomeException("The studio did not answer in time.", ex)
                    : new StudioException(504, "The studio did not answer in time.", "Timeout", ex);
            }
        }
    }

    private async Task<string> TokenAsync(CancellationToken budget, CancellationToken ct)
    {
        try
        {
            return await _tokens.GetAsync(budget);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new StudioException(504, "The studio did not answer in time.", "Timeout", ex);
        }
    }

    private StudioException Refused(string operation, HttpStatusCode status, string? body, Exception inner)
    {
        var (code, message) = ReadError(body);
        var number = (int)status;
        _logger.LogWarning("Studio {Operation} refused with {Status} {Code}", operation, number, code);

        if (number is 401 or 403)
            return new StudioException(502, "The studio is unavailable right now.", code ?? "Denied", inner);
        if (number == 429)
            return new StudioException(503, "The studio is busy; try again shortly.", code ?? "RateLimited", inner);
        if (number == 404)
            return new StudioException(404, message ?? "The studio does not know that.", code, inner);
        if (number == 409)
            return new StudioException(409, message ?? "The studio refused that request.", code, inner);
        if (number is >= 400 and < 500)
            return new StudioException(422, message ?? "The studio refused that request.", code, inner);
        return new StudioException(502, "The studio is unavailable right now.", code ?? "UpstreamError", inner);
    }

    /// <summary>Reads an Error object with Message and Code defensively: the body may be anything.</summary>
    private static (string? Code, string? Message) ReadError(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return (null, null);
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("Error", out var error) && error.ValueKind == JsonValueKind.Object)
            {
                string? Read(string name) =>
                    error.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
                return (Read("Code"), Read("Message"));
            }
        }
        catch (JsonException)
        {
        }
        return (null, null);
    }

    // ----- site time zone -----

    /// <summary>The studio's own time zone. Every class and session time the studio sends is local to it.</summary>
    public async Task<TimeZoneInfo> GetZoneAsync(CancellationToken ct)
    {
        var zone = _zone;
        if (zone is not null && _time.GetUtcNow() - _zoneLoaded < ZoneLifetime) return zone;

        await _zoneGate.WaitAsync(ct);
        try
        {
            if (_zone is not null && _time.GetUtcNow() - _zoneLoaded < ZoneLifetime) return _zone;

            var siteId = int.TryParse(_settings.SiteId, out var id) ? id : (int?)null;
            var sites = await CallAsync("GetSites", false, ct, (c, site, auth, t) => c.SiteApi.GetSites(
                new GetSitesOperationRequest
                {
                    Authorization = auth,
                    RequestSiteIds = siteId is null ? null : [siteId.Value],
                },
                // GetSites has no site member on its request record; the header names the site the token is for.
                new RequestOptions { Headers = [new HeaderParam("siteId", site)] },
                t));

            var name = sites.Sites?.FirstOrDefault()?.TimeZone;
            if (string.IsNullOrWhiteSpace(name))
                throw new StudioException(502, "The studio's time zone is unknown.", "NoTimeZone");
            try
            {
                _zone = TimeZoneInfo.FindSystemTimeZoneById(name);
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                _logger.LogError(ex, "Studio time zone {Zone} is not known on this host", name);
                throw new StudioException(502, "The studio's time zone is unknown.", "NoTimeZone", ex);
            }
            _zoneLoaded = _time.GetUtcNow();
            return _zone;
        }
        finally
        {
            _zoneGate.Release();
        }
    }

    /// <summary>
    /// The studio sends local wall-clock times without an offset; the SDK parses them with the host's
    /// offset, which is meaningless. Take the wall-clock reading and attach the studio's real offset.
    /// </summary>
    public static DateTimeOffset FromStudioLocal(DateTimeOffset parsed, TimeZoneInfo zone)
    {
        var wall = DateTime.SpecifyKind(parsed.DateTime, DateTimeKind.Unspecified);
        return new DateTimeOffset(wall, zone.GetUtcOffset(wall));
    }

    /// <summary>
    /// The start of a studio calendar day, with the studio's own offset. The studio turns a date-time into its
    /// local day, so midnight with another offset (UTC, say) would name the day before.
    /// </summary>
    public static DateTimeOffset DayStart(DateOnly day, TimeZoneInfo zone)
    {
        var wall = day.ToDateTime(TimeOnly.MinValue);
        return new DateTimeOffset(wall, zone.GetUtcOffset(wall));
    }

    public async Task<DateOnly> TodayAsync(CancellationToken ct)
    {
        var zone = await GetZoneAsync(ct);
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_time.GetUtcNow(), zone).DateTime);
    }
}

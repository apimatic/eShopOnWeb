using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The one place that talks to Mindbody: it holds the SDK client, supplies the staff token, retries a
/// refused token once, turns every SDK failure into a <see cref="StudioException"/>, and caches the
/// slow-changing studio facts (site time zone, session types).
/// </summary>
public class MindbodyGateway
{
    private static readonly TimeSpan FactsLifetime = TimeSpan.FromHours(1);

    private readonly StaffTokenService _tokens;
    private readonly ILogger<MindbodyGateway> _logger;
    private readonly SemaphoreSlim _factsGate = new(1, 1);
    private TimeZoneInfo? _zone;
    private IReadOnlyList<SessionType>? _sessionTypes;
    private DateTimeOffset _factsLoaded;

    public MindbodyGateway(MindbodyPublicApiClient client, StaffTokenService tokens, IOptions<MindbodySettings> settings,
        ILogger<MindbodyGateway> logger)
    {
        Client = client;
        _tokens = tokens;
        SiteId = settings.Value.SiteId!;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client { get; }
    public string SiteId { get; }

    /// <summary>Runs a call with the staff token; a refused token is replaced once and the call repeated.</summary>
    public async Task<T> CallAsync<T>(string operation, Func<string, Task<T>> call, CancellationToken ct)
    {
        var started = Environment.TickCount64;
        string token = await GetTokenAsync(ct);
        try
        {
            try
            {
                return await call(token);
            }
            catch (ApiException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                _logger.LogWarning("Studio refused the staff token on {Operation} ({Status}); issuing a new one", operation, (int)ex.StatusCode);
                await _tokens.InvalidateAsync(token, ct);
                token = await GetTokenAsync(ct);
                return await call(token);
            }
        }
        finally
        {
            _logger.LogDebug("Studio call {Operation} took {Elapsed} ms", operation, Environment.TickCount64 - started);
        }
    }

    private async Task<string> GetTokenAsync(CancellationToken ct)
    {
        try
        {
            return await _tokens.GetAsync(ct);
        }
        catch (Exception ex) when (ex is SdkException)
        {
            throw Translate(ex);
        }
    }

    /// <summary>Is this a refusal of the request (the provider acted on it and said no), as opposed to an unknown outcome?</summary>
    public static bool IsRefusal(Exception ex) =>
        ex is ApiException api && (int)api.StatusCode is >= 400 and < 500
        && api.StatusCode is not (HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests);

    public StudioException Translate(Exception ex)
    {
        switch (ex)
        {
            case StudioException s:
                return s;
            case ResponseDeserializationException r when (int)r.StatusCode < 400:
                _logger.LogError(ex, "Studio sent a response that could not be read");
                return new StudioException(502, "The studio sent a response that could not be processed.");
            case ApiException api:
                var body = (api as ApiException<RawError>)?.Error.ReadAsString();
                var (code, message) = ReadError(body);
                _logger.LogWarning("Studio refused a call: HTTP {Status} {Code} {Message}", (int)api.StatusCode, code, message);
                return FromStatus(api.StatusCode, message, ex);
            case SdkTimeoutException:
                _logger.LogWarning(ex, "Studio did not answer in time");
                return new StudioException(503, "The studio did not answer in time. Please try again.", ex);
            case SdkConnectionException:
                _logger.LogWarning(ex, "Studio could not be reached");
                return new StudioException(503, "The studio could not be reached. Please try again.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Studio credentials are missing or were refused");
                return new StudioException(502, "The studio is unavailable.", ex);
            default:
                _logger.LogError(ex, "Unexpected studio failure");
                return new StudioException(502, "The studio is unavailable.", ex);
        }
    }

    private static StudioException FromStatus(HttpStatusCode status, string? message, Exception ex)
    {
        int code = (int)status;
        if (code is 401 or 403)
            return new StudioException(502, "The studio is unavailable.", ex);
        if (code == 429)
            return new StudioException(503, "The studio is busy. Please try again.", ex);
        if (code is >= 400 and < 500)
        {
            var mapped = code is 404 or 409 ? code : 422;
            return new StudioException(mapped, string.IsNullOrWhiteSpace(message) ? "The studio rejected the request." : message, ex);
        }
        return new StudioException(502, "The studio is unavailable.", ex);
    }

    private static (string? Code, string? Message) ReadError(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return (null, null);
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("Error", out var err)
                && err.ValueKind == JsonValueKind.Object)
            {
                string? code = err.TryGetProperty("Code", out var c) ? c.ToString() : null;
                string? msg = err.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                return (code, msg);
            }
        }
        catch (JsonException)
        {
        }
        return (null, null);
    }

    // ---- studio facts -------------------------------------------------------------------------

    public async Task<TimeZoneInfo> GetZoneAsync(CancellationToken ct)
    {
        await EnsureFactsAsync(ct);
        return _zone!;
    }

    public async Task<IReadOnlyList<SessionType>> GetSessionTypesAsync(CancellationToken ct)
    {
        await EnsureFactsAsync(ct);
        return _sessionTypes!;
    }

    private async Task EnsureFactsAsync(CancellationToken ct)
    {
        if (_zone is not null && DateTimeOffset.UtcNow - _factsLoaded < FactsLifetime)
            return;
        await _factsGate.WaitAsync(ct);
        try
        {
            if (_zone is not null && DateTimeOffset.UtcNow - _factsLoaded < FactsLifetime)
                return;
            try
            {
                var zone = await LoadZoneAsync(ct);
                var types = await LoadSessionTypesAsync(ct);
                _zone = zone;
                _sessionTypes = types;
                _factsLoaded = DateTimeOffset.UtcNow;
            }
            catch (Exception ex) when (ex is SdkException)
            {
                // Keep serving the last known facts when a refresh fails; fail only when there are none.
                if (_zone is null)
                    throw Translate(ex);
                _logger.LogWarning(ex, "Refreshing the studio facts failed; using the previous ones");
            }
        }
        finally
        {
            _factsGate.Release();
        }
    }

    private async Task<TimeZoneInfo> LoadZoneAsync(CancellationToken ct)
    {
        var response = await CallAsync("GetSites", token => Client.SiteApi.GetSites(new GetSitesOperationRequest
        {
            Authorization = token,
            RequestSiteIds = int.TryParse(SiteId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) ? [id] : null,
        }, cancellationToken: ct), ct);

        var zoneId = response.Sites?.FirstOrDefault()?.TimeZone;
        if (string.IsNullOrWhiteSpace(zoneId))
            throw new StudioException(502, "The studio did not report its time zone.");
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(zoneId);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            if (TimeZoneInfo.TryConvertWindowsIdToIanaId(zoneId, out var iana))
                return TimeZoneInfo.FindSystemTimeZoneById(iana);
            if (TimeZoneInfo.TryConvertIanaIdToWindowsId(zoneId, out var win))
                return TimeZoneInfo.FindSystemTimeZoneById(win);
            _logger.LogError(ex, "The studio time zone {Zone} is not known on this host", zoneId);
            throw new StudioException(502, "The studio's time zone could not be resolved.");
        }
    }

    private async Task<IReadOnlyList<SessionType>> LoadSessionTypesAsync(CancellationToken ct)
    {
        var all = new List<SessionType>();
        const int limit = 100;
        for (int page = 0; page < 10; page++)
        {
            var response = await CallAsync("GetSessionTypes", token => Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = SiteId,
                Authorization = token,
                RequestOnlineOnly = true,
                RequestLimit = limit,
                RequestOffset = all.Count,
            }, cancellationToken: ct), ct);
            var items = response.SessionTypes ?? [];
            all.AddRange(items);
            if (items.Count == 0 || (response.PaginationResponse?.TotalResults is { } total && all.Count >= total))
                break;
        }
        return all;
    }

    // ---- time helpers ---------------------------------------------------------------------------
    // Mindbody sends most date-times as the studio's wall clock without an offset; the SDK reads such a
    // value as UTC, so its clock reading is the studio's local time.

    /// <summary>Turns a value read from Mindbody (studio wall clock) into a date-time with the studio's UTC offset.</summary>
    public static DateTimeOffset FromStudioWall(DateTimeOffset wire, TimeZoneInfo zone) => AtWall(wire.DateTime, zone);

    public static DateTimeOffset AtWall(DateTime wall, TimeZoneInfo zone)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wall))
            wall = wall.AddHours(1);
        return new DateTimeOffset(wall, zone.GetUtcOffset(wall));
    }

    /// <summary>The studio wall clock of an instant.</summary>
    public static DateTime WallOf(DateTimeOffset instant, TimeZoneInfo zone) =>
        DateTime.SpecifyKind(TimeZoneInfo.ConvertTime(instant, zone).DateTime, DateTimeKind.Unspecified);

    /// <summary>The value to send Mindbody for a studio wall-clock time.</summary>
    public static DateTimeOffset ToStudioWire(DateTime wall) => new(DateTime.SpecifyKind(wall, DateTimeKind.Unspecified), TimeSpan.Zero);
}

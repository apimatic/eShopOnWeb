using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Models;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The one place Mindbody is called from. It owns the per-request time budget, the staff token,
/// the translation of SDK failures into app answers, hand-paging and the cached studio facts
/// (time zone, locations, session types, referral types).
/// </summary>
public class StudioGateway : IDisposable
{
    public const int PageSize = 100;
    public const int MaxPages = 10;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan SiteZoneTtl = TimeSpan.FromHours(6);
    private static readonly TimeSpan FactsTtl = TimeSpan.FromMinutes(10);

    private readonly MindbodyPublicApiClient _client;
    private readonly StudioTokenProvider _tokens;
    private readonly MindbodySettings _settings;
    private readonly IMemoryCache _cache;
    private readonly ILogger<StudioGateway> _logger;
    private readonly CancellationTokenSource _budget;

    public StudioGateway(MindbodyPublicApiClient client, StudioTokenProvider tokens, IOptions<MindbodySettings> settings,
        IMemoryCache cache, ILogger<StudioGateway> logger, IHttpContextAccessor accessor)
    {
        _client = client;
        _tokens = tokens;
        _settings = settings.Value;
        _cache = cache;
        _logger = logger;
        _budget = CancellationTokenSource.CreateLinkedTokenSource(accessor.HttpContext?.RequestAborted ?? CancellationToken.None);
        _budget.CancelAfter(Budget);
    }

    public MindbodyPublicApiClient Client => _client;
    public string SiteId => _settings.SiteId!;
    public CancellationToken Ct => _budget.Token;

    public void Dispose() => _budget.Dispose();

    // ---------------------------------------------------------------- calls

    /// <summary>Runs one SDK operation with the staff token. A rejected token is replaced once.</summary>
    public async Task<T> CallAsync<T>(Func<string, CancellationToken, Task<T>> operation, bool write = false, bool staff = true)
    {
        for (var attempt = 0; ; attempt++)
        {
            // staff: false sends no user token, only the API key and site: how the studio's own sign-up works
            var token = staff ? await _tokens.GetTokenAsync(Ct) : string.Empty;
            try
            {
                return await operation(token, Ct);
            }
            catch (ApiException<RawError> ex) when (staff && attempt == 0 && IsTokenRejection(ex))
            {
                _logger.LogWarning("Studio staff token was rejected (HTTP {Status}); re-issuing it", (int)ex.StatusCode);
                await _tokens.InvalidateAsync(token, Ct);
            }
            catch (Exception ex) when (ex is not StudioException)
            {
                throw Translate(ex, write);
            }
        }
    }

    private static bool IsTokenRejection(ApiException<RawError> ex)
    {
        if (ex.StatusCode == HttpStatusCode.Unauthorized) return true;
        var (code, _) = ParseError(ex.Error);
        return ex.StatusCode == HttpStatusCode.BadRequest &&
               (code?.Contains("Token", StringComparison.OrdinalIgnoreCase) ?? false);
    }

    internal static (string? Code, string? Message) ParseError(RawError raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw.ReadAsString());
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("Error", out var error) && error.ValueKind == JsonValueKind.Object)
            {
                var code = error.TryGetProperty("Code", out var c) ? c.ToString() : null;
                var message = error.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                return (code, message);
            }
        }
        catch (Exception)
        {
            // not JSON: no detail
        }
        return (null, null);
    }

    /// <summary>
    /// Every SDK failure becomes a StudioException with a caller-safe reason, or a
    /// StudioUnknownOutcomeException for a write that may have landed.
    /// </summary>
    private Exception Translate(Exception ex, bool write)
    {
        switch (ex)
        {
            case OperationCanceledException:
                if (_budget.IsCancellationRequested)
                {
                    return write ? new StudioUnknownOutcomeException(ex)
                                 : new StudioException(503, "The studio did not answer in time. Please try again.", ex);
                }
                return ex;

            case ApiException<RawError> api:
            {
                var status = (int)api.StatusCode;
                var (code, message) = ParseError(api.Error);
                _logger.LogWarning("Studio call {Method} {Path} returned HTTP {Status} code {Code}",
                    api.Method, api.RequestUri?.AbsolutePath, status, code);
                if (status is 401 or 403 or 429)
                    return new StudioException(503, "The studio service is temporarily unavailable.", ex);
                if (status >= 500)
                    return write ? new StudioUnknownOutcomeException(ex)
                                 : new StudioException(503, "The studio service is temporarily unavailable.", ex);
                var reason = string.IsNullOrWhiteSpace(message)
                    ? "The studio could not complete the request."
                    : (message.Length > 200 ? message[..200] : message);
                return new StudioException(status is 404 or 409 ? status : 422, reason, ex);
            }

            case ResponseDeserializationException de:
            {
                var status = (int)de.StatusCode;
                _logger.LogError("Studio answered HTTP {Status} with a body that could not be read", status);
                var ambiguous = write && (status is >= 200 and < 300 || status >= 500);
                return ambiguous
                    ? new StudioUnknownOutcomeException(ex)
                    : new StudioException(503, "The studio service is temporarily unavailable.", ex);
            }

            case SdkConnectionException:
                _logger.LogError(ex, "Studio connection failure");
                return write ? new StudioUnknownOutcomeException(ex)
                             : new StudioException(503, "The studio did not answer in time. Please try again.", ex);

            case SdkException:
                _logger.LogError(ex, "Studio call failed");
                return new StudioException(503, "The studio service is temporarily unavailable.", ex);

            default:
                return ex;
        }
    }

    /// <summary>Reads every page (bounded) and says whether the result was cut short.</summary>
    public async Task<(List<T> Items, bool Truncated)> PageAsync<T>(
        Func<string, CancellationToken, int, int, Task<(IReadOnlyList<T>? Items, int? Total)>> fetch)
    {
        var all = new List<T>();
        for (var page = 0; page < MaxPages; page++)
        {
            var offset = page * PageSize;
            var (items, total) = await CallAsync((token, ct) => fetch(token, ct, PageSize, offset));
            var count = items?.Count ?? 0;
            if (items is not null) all.AddRange(items);
            if (count < PageSize || (total.HasValue && all.Count >= total.Value))
                return (all, false);
        }
        return (all, true);
    }

    // ---------------------------------------------------------------- site facts

    public async Task<TimeZoneInfo> GetSiteZoneAsync()
    {
        if (_cache.TryGetValue<TimeZoneInfo>("studio:zone", out var cached) && cached is not null) return cached;

        var response = await CallAsync((token, ct) => _client.SiteApi.GetSites(new GetSitesOperationRequest
        {
            Authorization = token,
            RequestSiteIds = int.TryParse(SiteId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) ? new[] { id } : null,
        }, new RequestOptions { Headers = new[] { new HeaderParam("siteId", SiteId) } }, ct));
        // (GetSitesOperationRequest has no SiteId member, yet the API refuses the call without the siteId header.)

        var name = response.Sites?.FirstOrDefault()?.TimeZone;
        TimeZoneInfo? zone = null;
        if (!string.IsNullOrWhiteSpace(name))
        {
            if (!TimeZoneInfo.TryFindSystemTimeZoneById(name, out zone) &&
                TimeZoneInfo.TryConvertIanaIdToWindowsId(name, out var windows))
            {
                TimeZoneInfo.TryFindSystemTimeZoneById(windows, out zone);
            }
        }
        if (zone is null)
        {
            _logger.LogError("The studio site time zone could not be resolved");
            throw new StudioException(503, "The studio schedule is temporarily unavailable.");
        }
        _cache.Set("studio:zone", zone, SiteZoneTtl);
        return zone;
    }

    public async Task<IReadOnlyList<Location>> GetLocationsAsync()
    {
        if (_cache.TryGetValue<IReadOnlyList<Location>>("studio:locations", out var cached) && cached is not null) return cached;
        var (items, truncated) = await PageAsync<Location>(async (token, ct, limit, offset) =>
        {
            var r = await _client.SiteApi.GetLocations(new GetLocationsOperationRequest
            { Authorization = token, SiteId = SiteId, RequestLimit = limit, RequestOffset = offset }, cancellationToken: ct);
            return (r.Locations, r.PaginationResponse?.TotalResults);
        });
        if (truncated) throw new StudioException(503, "The studio locations could not be fully read. Please try again.");
        _cache.Set<IReadOnlyList<Location>>("studio:locations", items, FactsTtl);
        return items;
    }

    public async Task<IReadOnlyList<SessionType>> GetSessionTypesAsync()
    {
        if (_cache.TryGetValue<IReadOnlyList<SessionType>>("studio:sessiontypes", out var cached) && cached is not null) return cached;
        var (items, truncated) = await PageAsync<SessionType>(async (token, ct, limit, offset) =>
        {
            var r = await _client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            { Authorization = token, SiteId = SiteId, RequestOnlineOnly = true, RequestLimit = limit, RequestOffset = offset }, cancellationToken: ct);
            return (r.SessionTypes, r.PaginationResponse?.TotalResults);
        });
        if (truncated) throw new StudioException(503, "The studio session types could not be fully read. Please try again.");
        _cache.Set<IReadOnlyList<SessionType>>("studio:sessiontypes", items, FactsTtl);
        return items;
    }

    public async Task<IReadOnlyList<string>> GetReferralTypesAsync()
    {
        if (_cache.TryGetValue<IReadOnlyList<string>>("studio:referrals", out var cached) && cached is not null) return cached;
        var r = await CallAsync((token, ct) => _client.ClientApi.GetClientReferralTypes(
            new GetClientReferralTypesOperationRequest { Authorization = token, SiteId = SiteId }, cancellationToken: ct));
        IReadOnlyList<string> list = r.ReferralTypes ?? new List<string>();
        _cache.Set("studio:referrals", list, FactsTtl);
        return list;
    }
}

/// <summary>Conversions between Mindbody's wire values and the site's real time.</summary>
public static class SiteTime
{
    /// <summary>
    /// Mindbody sends site-local date-times with no offset; the SDK reads an offset-less value as UTC.
    /// The wall-clock digits are therefore the site's local time: attach the site zone's real offset.
    /// The digits are read from <c>raw.DateTime</c> (the value's own clock reading), never from its UTC
    /// form, so the result does not depend on which zone the server runs in.
    /// </summary>
    public static DateTimeOffset FromWire(DateTimeOffset raw, TimeZoneInfo zone) =>
        FromWall(raw.DateTime, zone);

    public static DateTimeOffset FromWall(DateTime wall, TimeZoneInfo zone)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wall)) wall = wall.AddHours(1); // spring-forward gap
        return new DateTimeOffset(wall, zone.GetUtcOffset(wall));
    }

    /// <summary>
    /// A query date: noon at the studio on that day. Mindbody converts an instant to the site's zone, so
    /// site-local noon lands on the intended day in every zone (midnight UTC would land on the day before).
    /// </summary>
    public static DateTimeOffset DateOnWire(DateOnly date, TimeZoneInfo zone) =>
        FromWall(date.ToDateTime(new TimeOnly(12, 0)), zone);

    /// <summary>A date of birth: noon UTC keeps the calendar date as written.</summary>
    public static DateTimeOffset DobOnWire(DateOnly date) =>
        new(date.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);

    /// <summary>A wall-clock time sent so the digits Mindbody sees are the site-local ones.</summary>
    public static DateTimeOffset WallOnWire(DateTimeOffset siteTime) =>
        new(DateTime.SpecifyKind(siteTime.DateTime, DateTimeKind.Unspecified), TimeSpan.Zero);

    public static DateOnly Today(TimeZoneInfo zone, TimeProvider clock) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), zone).DateTime);

    /// <summary>ISO-8601 date-time with an explicit UTC offset, e.g. 2026-12-11T07:00:00-08:00.</summary>
    public static string Iso(DateTimeOffset value) =>
        value.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);
}

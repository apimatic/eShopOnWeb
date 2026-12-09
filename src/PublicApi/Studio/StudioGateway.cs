using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>What a Mindbody call needs besides its own inputs.</summary>
public readonly record struct StudioCall(MindbodyPublicApiClient Client, string SiteId, string Token);

/// <summary>
/// The one place that calls Mindbody: adds the staff token and site id, re-issues the token once on 401/403 and
/// turns every SDK failure into either a <see cref="StudioException"/> (the request cannot be carried out) or,
/// for writes whose connection failed, a <see cref="StudioUnknownOutcomeException"/>.
/// Also holds the cached site facts (time zone, locations, session types, referral types).
/// </summary>
public class StudioGateway
{
    public const int PageSize = 100;
    public const int MaxPages = 20;

    private static readonly TimeSpan FactsLifetime = TimeSpan.FromMinutes(10);

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodyOptions _options;
    private readonly StaffTokenProvider _tokens;
    private readonly IMemoryCache _cache;
    private readonly ILogger<StudioGateway> _logger;

    public StudioGateway(MindbodyPublicApiClient client, MindbodyOptions options, StaffTokenProvider tokens,
        IMemoryCache cache, ILogger<StudioGateway> logger)
    {
        _client = client;
        _options = options;
        _tokens = tokens;
        _cache = cache;
        _logger = logger;
    }

    // ------------------------------------------------------------------ calls

    public Task<T> ReadAsync<T>(string operation, Func<StudioCall, Task<T>> call, CancellationToken ct) =>
        ExecuteAsync(operation, call, write: false, ct);

    public Task<T> WriteAsync<T>(string operation, Func<StudioCall, Task<T>> call, CancellationToken ct) =>
        ExecuteAsync(operation, call, write: true, ct);

    private async Task<T> ExecuteAsync<T>(string operation, Func<StudioCall, Task<T>> call, bool write, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            string? token = null;
            try
            {
                token = await _tokens.GetAsync(ct);
                return await call(new StudioCall(_client, _options.SiteId!, token));
            }
            catch (ApiException ex) when (token is not null && attempt == 0 && ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                // A refused staff token: issue a fresh one and send the call once more (the studio did not act on it).
                _tokens.Invalidate(token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && ex is not StudioException)
            {
                throw Translate(ex, operation, write);
            }
        }
    }

    private Exception Translate(Exception ex, string operation, bool write)
    {
        switch (ex)
        {
            case ResponseDeserializationException rde:
                _logger.LogWarning("Studio {Operation} returned an unreadable body (HTTP {Status})", operation, (int)rde.StatusCode);
                if ((int)rde.StatusCode < 300)
                    return write
                        ? new StudioUnknownOutcomeException($"{operation} answered with an unreadable body", ex, answered2xx: true)
                        : new StudioException(502, "StudioBadResponse", "The studio answered with a response that could not be read.", true, ex);
                return MapStatus(rde.StatusCode, null, null, operation, write, ex);

            case ApiException api:
            {
                string? code = null, message = null;
                if (api is ApiException<RawError> raw)
                {
                    try
                    {
                        var body = raw.Error.ReadAsJson<MindbodyPublicApi.Models.ApiErrorResponseModel>();
                        code = body?.Error?.Code;
                        message = body?.Error?.Message;
                    }
                    catch (Exception)
                    {
                        // a body that is not the documented error shape: keep the status only
                    }
                }
                return MapStatus(api.StatusCode, code, message, operation, write, ex);
            }

            case SdkTimeoutException:
                _logger.LogWarning("Studio {Operation} timed out", operation);
                return write
                    ? new StudioUnknownOutcomeException($"{operation} timed out", ex)
                    : new StudioException(504, "StudioTimeout", "The studio did not answer in time. Try again.", true, ex);

            case SdkConnectionException:
                _logger.LogWarning("Studio {Operation} could not reach the studio", operation);
                return write
                    ? new StudioUnknownOutcomeException($"{operation} lost its connection", ex)
                    : StudioException.Unavailable("The studio could not be reached. Try again.", ex);

            case AuthSchemeException:
                _logger.LogError(ex, "Studio credentials are missing or were refused ({Operation})", operation);
                return new StudioException(503, "StudioNotConfigured", "The studio integration is not available.", false, ex);

            case InvalidOperationException:
                _logger.LogError(ex, "Studio {Operation} failed", operation);
                return new StudioException(502, "StudioBadResponse", "The studio integration could not complete the request.", true, ex);

            default:
                return ex;
        }
    }

    private Exception MapStatus(HttpStatusCode status, string? code, string? message, string operation, bool write, Exception inner)
    {
        var s = (int)status;
        _logger.LogWarning("Studio {Operation} answered HTTP {Status} code {Code}", operation, s, code);
        var reason = string.IsNullOrWhiteSpace(message) ? $"The studio refused the request ({code ?? s.ToString()})." : message!;
        var errorCode = code ?? "StudioRefused";
        if (s == 408 && write) return new StudioUnknownOutcomeException($"{operation} answered 408", inner);
        if (s >= 500) return write
            ? new StudioUnknownOutcomeException($"{operation} answered {s}", inner)
            : StudioException.Unavailable("The studio is not available. Try again.", inner);
        if (s is 408 or 425 or 429) return StudioException.Unavailable("The studio is busy. Try again.", inner);
        if (s is 401 or 403) return new StudioException(502, "StudioNotAuthorised", "The studio integration is not authorised for this request.", false, inner);
        var mapped = s switch { 400 => 400, 402 => 402, 404 => 404, 409 => 409, _ => 422 };
        return new StudioException(mapped, errorCode, reason, false, inner);
    }

    // ------------------------------------------------------------------ paging

    /// <summary>Walks a limit/offset list to its end or to the page cap; reports whether the cap cut it short.</summary>
    public static async Task<PagedResult<T>> ReadPagesAsync<T>(
        Func<int, int, Task<(IReadOnlyList<T>? Items, int? Total)>> fetch)
    {
        var all = new List<T>();
        int? total = null;
        for (var page = 0; page < MaxPages; page++)
        {
            var (items, pageTotal) = await fetch(page * PageSize, PageSize);
            total = pageTotal ?? total;
            if (items is null || items.Count == 0) return new PagedResult<T>(all, true, total);
            all.AddRange(items);
            if (total is not null && all.Count >= total) return new PagedResult<T>(all, true, total);
            if (total is null && items.Count < PageSize) return new PagedResult<T>(all, true, total);
        }
        return new PagedResult<T>(all, false, total);
    }

    // ------------------------------------------------------------------ site facts

    public async Task<TimeZoneInfo> GetZoneAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue("studio:zone", out TimeZoneInfo? cached) && cached is not null) return cached;

        var sites = await ReadAsync("GetSites", c => c.Client.SiteApi.GetSites(
            new MindbodyPublicApi.Requests.SiteApi.GetSitesOperationRequest
            {
                RequestSiteIds = [int.Parse(_options.SiteId!)],
                // GetSites refuses a staff token (DeniedAccess): it is called with the API key alone.
            }, requestOptions: new MindbodyPublicApi.Core.RequestOptions
                {
                    // GetSites refuses a staff token (DeniedAccess), and an empty header value is invalid: send none.
                    Headers = [new MindbodyPublicApi.Core.Models.HeaderParam("authorization", null)],
                }, cancellationToken: ct), ct);

        var id = sites.Sites?.FirstOrDefault()?.TimeZone;
        TimeZoneInfo zone;
        try
        {
            zone = TimeZoneInfo.FindSystemTimeZoneById(id ?? throw new TimeZoneNotFoundException());
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            _logger.LogError(ex, "The studio time zone {TimeZone} is not known on this host", id);
            throw new StudioException(503, "StudioTimeZone", "The studio time zone could not be determined.", false, ex);
        }

        _cache.Set("studio:zone", zone, TimeSpan.FromHours(1));
        return zone;
    }

    public Task<IReadOnlyList<MindbodyPublicApi.Models.Location>> GetLocationsAsync(CancellationToken ct) =>
        CachedAsync<IReadOnlyList<MindbodyPublicApi.Models.Location>>("studio:locations", async () =>
        {
            var r = await ReadPagesAsync<MindbodyPublicApi.Models.Location>(async (offset, limit) =>
            {
                var res = await ReadAsync("GetLocations", c => c.Client.SiteApi.GetLocations(
                    new MindbodyPublicApi.Requests.SiteApi.GetLocationsOperationRequest
                    {
                        RequestLimit = limit,
                        RequestOffset = offset,
                        SiteId = c.SiteId,
                        Authorization = c.Token,
                    }, cancellationToken: ct), ct);
                return (res.Locations, res.PaginationResponse?.TotalResults);
            });
            return r.Items;
        });

    public Task<IReadOnlyList<MindbodyPublicApi.Models.SessionType>> GetSessionTypesAsync(CancellationToken ct) =>
        CachedAsync<IReadOnlyList<MindbodyPublicApi.Models.SessionType>>("studio:sessiontypes", async () =>
        {
            var r = await ReadPagesAsync<MindbodyPublicApi.Models.SessionType>(async (offset, limit) =>
            {
                var res = await ReadAsync("GetSessionTypes", c => c.Client.SiteApi.GetSessionTypes(
                    new MindbodyPublicApi.Requests.SiteApi.GetSessionTypesOperationRequest
                    {
                        RequestOnlineOnly = true,
                        RequestLimit = limit,
                        RequestOffset = offset,
                        SiteId = c.SiteId,
                        Authorization = c.Token,
                    }, cancellationToken: ct), ct);
                return (res.SessionTypes, res.PaginationResponse?.TotalResults);
            });
            return r.Items;
        });

    public Task<IReadOnlyList<string>> GetReferralTypesAsync(CancellationToken ct) =>
        CachedAsync<IReadOnlyList<string>>("studio:referrals", async () =>
        {
            var res = await ReadAsync("GetClientReferralTypes", c => c.Client.ClientApi.GetClientReferralTypes(
                new MindbodyPublicApi.Requests.ClientApi.GetClientReferralTypesOperationRequest
                {
                    SiteId = c.SiteId,
                    Authorization = c.Token,
                }, cancellationToken: ct), ct);
            return res.ReferralTypes ?? [];
        });

    public Task<IReadOnlyList<string>> GetRequiredClientFieldsAsync(CancellationToken ct) =>
        CachedAsync<IReadOnlyList<string>>("studio:requiredfields", async () =>
        {
            var res = await ReadAsync("GetRequiredClientFields", c => c.Client.ClientApi.GetRequiredClientFields(
                new MindbodyPublicApi.Requests.ClientApi.GetRequiredClientFieldsRequest
                {
                    SiteId = c.SiteId,
                    Authorization = c.Token,
                }, cancellationToken: ct), ct);
            return res.RequiredClientFields ?? [];
        });

    private async Task<T> CachedAsync<T>(string key, Func<Task<T>> load)
    {
        if (_cache.TryGetValue(key, out T? cached) && cached is not null) return cached;
        var value = await load();
        _cache.Set(key, value, FactsLifetime);
        return value;
    }

    // ------------------------------------------------------------------ time

    /// <summary>
    /// Mindbody sends class, availability and appointment times as the studio's wall clock without an offset, so the
    /// deserialized value carries the host's offset. Keep the wall clock, apply the studio zone's offset for that instant.
    /// </summary>
    public static DateTimeOffset FromStudioWallClock(DateTimeOffset raw, TimeZoneInfo zone) =>
        FromWallClock(DateTime.SpecifyKind(raw.DateTime, DateTimeKind.Unspecified), zone);

    public static DateTimeOffset FromWallClock(DateTime wall, TimeZoneInfo zone)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wall)) wall = wall.AddHours(1);
        var offset = zone.IsAmbiguousTime(wall) ? zone.GetAmbiguousTimeOffsets(wall).Max() : zone.GetUtcOffset(wall);
        return new DateTimeOffset(wall, offset);
    }

    /// <summary>
    /// A studio wall-clock value as it goes to Mindbody: with the studio zone's own offset, which Mindbody converts
    /// back to the same wall clock (an offset of zero would be shifted into another hour or day).
    /// </summary>
    public static DateTimeOffset Wire(DateTime wall, TimeZoneInfo zone) => FromWallClock(wall, zone);

    /// <summary>
    /// A studio wall-clock value in a JSON request body. Mindbody converts an offset in a body to UTC and then reads the
    /// result as the studio's wall clock, so the wall clock is sent as written with an offset of zero.
    /// </summary>
    public static DateTimeOffset WireBody(DateTime wall) => new(DateTime.SpecifyKind(wall, DateTimeKind.Unspecified), TimeSpan.Zero);

    /// <summary>The instant expressed with the studio zone's UTC offset valid at that instant.</summary>
    public static DateTimeOffset ToStudioTime(DateTimeOffset instant, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(instant, zone);
}

public record PagedResult<T>(IReadOnlyList<T> Items, bool IsComplete, int? TotalResults);

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Facts about the studio site (time zone, locations, referral types, session types), cached with a TTL.</summary>
public class StudioSite
{
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(30);
    private const int PageSize = 100;
    private const int MaxPages = 20;

    private readonly MindbodyGateway _mb;
    private readonly IMemoryCache _cache;

    public StudioSite(MindbodyGateway mb, IMemoryCache cache)
    {
        _mb = mb;
        _cache = cache;
    }

    public async Task<TimeZoneInfo> GetTimeZoneAsync(CancellationToken ct)
    {
        var id = await Cached("studio:tz", async () =>
        {
            // GetSites has no SiteId member on its request record, but the user token is bound to the site.
            var response = await _mb.ReadAsync("GetSites", (token, c) => _mb.Sdk.SiteApi.GetSites(new GetSitesOperationRequest
            {
                Authorization = token,
                RequestSiteIds = new[] { _mb.SiteIdNumber },
            }, new MindbodyPublicApi.Core.RequestOptions
            {
                Headers = new[] { new MindbodyPublicApi.Core.Models.HeaderParam("SiteId", _mb.SiteId) },
            }, c), ct);
            var site = response.Sites?.FirstOrDefault(s => s.Id == _mb.SiteIdNumber) ?? response.Sites?.FirstOrDefault();
            if (string.IsNullOrWhiteSpace(site?.TimeZone))
                throw new StudioException(503, "site_time_zone_unknown", "The studio's time zone is not available.");
            return site!.TimeZone!;
        });
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            throw new StudioException(503, "site_time_zone_unknown", "The studio's time zone is not available.", ex);
        }
    }

    public Task<List<Location>> GetLocationsAsync(CancellationToken ct) => Cached("studio:locations", async () =>
    {
        var (items, _, truncated) = await _mb.ReadAllPagesAsync("GetLocations",
            (token, limit, offset, c) => _mb.Sdk.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                SiteId = _mb.SiteId, Authorization = token, RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: c),
            r => r.Locations, r => r.PaginationResponse, PageSize, MaxPages, ct);
        if (truncated) throw new StudioException(503, "catalog_incomplete", "The studio's locations could not be read completely.");
        return items;
    });

    public Task<List<string>> GetReferralTypesAsync(CancellationToken ct) => Cached("studio:referrals", async () =>
    {
        var r = await _mb.ReadAsync("GetClientReferralTypes", (token, c) => _mb.Sdk.ClientApi.GetClientReferralTypes(
            new GetClientReferralTypesOperationRequest { SiteId = _mb.SiteId, Authorization = token }, cancellationToken: c), ct);
        return (r.ReferralTypes ?? Array.Empty<string>()).ToList();
    });

    public Task<List<SessionType>> GetSessionTypesAsync(CancellationToken ct) => Cached("studio:sessiontypes", async () =>
    {
        var (items, _, truncated) = await _mb.ReadAllPagesAsync("GetSessionTypes",
            (token, limit, offset, c) => _mb.Sdk.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = _mb.SiteId, Authorization = token, RequestOnlineOnly = true, RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: c),
            r => r.SessionTypes, r => r.PaginationResponse, PageSize, MaxPages, ct);
        if (truncated) throw new StudioException(503, "catalog_incomplete", "The studio's session types could not be read completely.");
        return items;
    });

    public async Task<SessionType> RequireSessionTypeAsync(int id, CancellationToken ct)
    {
        var types = await GetSessionTypesAsync(ct);
        return types.FirstOrDefault(t => t.Id == id)
            ?? throw new StudioException(404, "unknown_session_type", $"Session type {id} is not offered by the studio.");
    }

    private async Task<T> Cached<T>(string key, Func<Task<T>> factory) where T : notnull
    {
        if (_cache.TryGetValue(key, out T? hit) && hit is not null) return hit;
        var value = await factory();   // a failure is never cached
        _cache.Set(key, value, Ttl);
        return value;
    }
}

/// <summary>Time conversion: every time returned carries an explicit offset of the studio's time zone.</summary>
public static class StudioTime
{
    /// <summary>A Mindbody date-time that is the studio's wall-clock time (the offset the JSON reader attached is meaningless).</summary>
    public static DateTimeOffset FromSiteLocal(DateTimeOffset raw, TimeZoneInfo tz) => FromSiteLocal(raw.DateTime, tz);

    public static DateTimeOffset FromSiteLocal(DateTime wall, TimeZoneInfo tz)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (tz.IsInvalidTime(wall)) wall = wall.AddHours(1);
        return new DateTimeOffset(wall, tz.GetUtcOffset(wall));
    }

    /// <summary>The studio's wall-clock time carried with offset zero, the form the studio accepts in a request body.</summary>
    public static DateTimeOffset AsStudioClock(DateTimeOffset siteLocal) => new(siteLocal.DateTime, TimeSpan.Zero);

    /// <summary>Midnight (studio time) at the start of a calendar day.</summary>
    public static DateTimeOffset StartOfDay(DateOnly day, TimeZoneInfo tz) =>
        FromSiteLocal(day.ToDateTime(TimeOnly.MinValue), tz);

    public static DateOnly Today(TimeZoneInfo tz, TimeProvider time) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(time.GetUtcNow(), tz).DateTime);

    public static DateTimeOffset InZone(DateTimeOffset instant, TimeZoneInfo tz) => TimeZoneInfo.ConvertTime(instant, tz);
}

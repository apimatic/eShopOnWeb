using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Reference data that changes rarely (site time zone, locations, session types, referral types, required
/// client fields), cached for a few minutes so a long-running process never serves it stale for long.
/// Classes, slots, bookings and staff are never cached.
/// </summary>
public class StudioReference
{
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ZoneTtl = TimeSpan.FromMinutes(15);
    public const string TimeFormat = "yyyy-MM-dd'T'HH:mm:sszzz";

    private readonly MindbodyGateway _gw;
    private readonly IMemoryCache _cache;

    public StudioReference(MindbodyGateway gateway, IMemoryCache cache)
    {
        _gw = gateway;
        _cache = cache;
    }

    private async Task<T> Cached<T>(string key, TimeSpan ttl, Func<Task<T>> load)
    {
        if (_cache.TryGetValue(key, out T? hit) && hit is not null) return hit;
        var value = await load();
        _cache.Set(key, value, ttl);
        return value;
    }

    // ------------------------------------------------------------ time zone

    public Task<TimeZoneInfo> GetZoneAsync(CancellationToken ct) => Cached($"studio:zone:{_gw.SiteId}", ZoneTtl, async () =>
    {
        var siteId = int.Parse(_gw.SiteId, CultureInfo.InvariantCulture);
        var response = await _gw.ReadAsync((token, ro, c) => _gw.Client.SiteApi.GetSites(
            new GetSitesOperationRequest { Authorization = token, RequestSiteIds = new[] { siteId } },
            _gw.SiteHeader(), c), ct);
        var id = response.Sites?.FirstOrDefault()?.TimeZone;
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new StudioException(502, "studio_unavailable", "The studio system did not report its time zone.");
        }
        return FindZone(id);
    });

    private static TimeZoneInfo FindZone(string id)
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            if (TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out var windows) && windows is not null)
            {
                try { return TimeZoneInfo.FindSystemTimeZoneById(windows); }
                catch (Exception ex2) when (ex2 is TimeZoneNotFoundException or InvalidTimeZoneException) { }
            }
            throw new StudioException(502, "studio_unavailable", "The studio's time zone is not known to this server.");
        }
    }

    /// <summary>
    /// Mindbody sends class and appointment times as site-local wall-clock time without an offset; the SDK
    /// attaches this server's own offset to them, so only the wall-clock part is meaningful. This puts the
    /// wall-clock time into the site's zone, with the correct UTC offset for that date.
    /// </summary>
    public static DateTimeOffset FromSiteWall(TimeZoneInfo zone, DateTimeOffset sdkValue) => FromWall(zone, sdkValue.DateTime);

    public static DateTimeOffset FromWall(TimeZoneInfo zone, DateTime wall)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wall)) wall = wall.AddHours(1);
        return new DateTimeOffset(wall, zone.GetUtcOffset(wall));
    }

    public static string Format(DateTimeOffset value) => value.ToString(TimeFormat, CultureInfo.InvariantCulture);

    public static DateOnly Today(TimeZoneInfo zone, TimeProvider? clock = null) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime((clock ?? TimeProvider.System).GetUtcNow(), zone).DateTime);

    /// <summary>
    /// A request value for a "day" parameter that Mindbody converts to the site's zone before comparing
    /// only the date: noon on that day, in the site zone, so the date survives the conversion.
    /// </summary>
    public static DateTimeOffset DayParam(TimeZoneInfo zone, DateOnly day) => FromWall(zone, day.ToDateTime(new TimeOnly(12, 0)));

    // ------------------------------------------------------------ reference lists

    public Task<List<Location>> GetLocationsAsync(CancellationToken ct) => Cached($"studio:locations:{_gw.SiteId}", Ttl, async () =>
    {
        var (items, complete) = await _gw.ReadAllAsync<Location>(async (token, offset, limit, c) =>
        {
            var r = await _gw.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                SiteId = _gw.SiteId, Authorization = token, RequestLimit = limit, RequestOffset = offset,
            }, null, c);
            return (r.Locations, r.PaginationResponse?.TotalResults);
        }, ct);
        RequireComplete(complete);
        return items;
    });

    public Task<List<SessionType>> GetSessionTypesAsync(CancellationToken ct) => Cached($"studio:sessiontypes:{_gw.SiteId}", Ttl, async () =>
    {
        var (items, complete) = await _gw.ReadAllAsync<SessionType>(async (token, offset, limit, c) =>
        {
            var r = await _gw.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = _gw.SiteId, Authorization = token, RequestOnlineOnly = true, RequestLimit = limit, RequestOffset = offset,
            }, null, c);
            return (r.SessionTypes, r.PaginationResponse?.TotalResults);
        }, ct);
        RequireComplete(complete);
        return items;
    });

    public Task<List<string>> GetReferralTypesAsync(CancellationToken ct) => Cached($"studio:referrals:{_gw.SiteId}", Ttl, async () =>
    {
        var r = await _gw.ReadAsync((token, ro, c) => _gw.Client.ClientApi.GetClientReferralTypes(
            new GetClientReferralTypesOperationRequest { SiteId = _gw.SiteId, Authorization = token }, ro, c), ct);
        return (r.ReferralTypes ?? Array.Empty<string>()).ToList();
    });

    public Task<List<string>> GetRequiredClientFieldsAsync(CancellationToken ct) => Cached($"studio:requiredfields:{_gw.SiteId}", Ttl, async () =>
    {
        var r = await _gw.ReadAsync((token, ro, c) => _gw.Client.ClientApi.GetRequiredClientFields(
            new GetRequiredClientFieldsRequest { SiteId = _gw.SiteId, Authorization = token }, ro, c), ct);
        return (r.RequiredClientFields ?? Array.Empty<string>()).ToList();
    });

    /// <summary>A capped read used to decide a refusal must not guess: an incomplete list is an upstream problem.</summary>
    public static void RequireComplete(bool complete)
    {
        if (!complete)
        {
            throw new StudioException(502, "upstream_result_incomplete", "The studio system returned too much data to check this request. Try again later.");
        }
    }

    public static bool IsAppointmentType(SessionType t)
    {
        if (t.AdditionalProperties.TryGetValue<string>("Type", out var type) && type is not null)
        {
            return string.Equals(type, "Appointment", StringComparison.OrdinalIgnoreCase);
        }
        return t.DefaultTimeLength is > 0;
    }
}

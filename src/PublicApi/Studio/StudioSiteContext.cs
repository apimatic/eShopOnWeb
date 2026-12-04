using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Studio-wide reference data read from Mindbody and cached for a short time (so changes show up without a restart).</summary>
public class StudioSiteContext
{
    public const int PageSize = 100;
    public const int MaxPages = 100;
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(10);

    private readonly MindbodyGateway _gw;
    private readonly IMemoryCache _cache;

    public StudioSiteContext(MindbodyGateway gw, IMemoryCache cache)
    {
        _gw = gw;
        _cache = cache;
    }

    /// <summary>Walks an offset/limit list. Returns whether the walk reached the end and the provider's total.</summary>
    public static async Task<(List<T> Items, bool Complete, int? Total)> WalkAsync<T>(
        Func<int, Task<(IReadOnlyList<T>? Items, PaginationResponse? Page)>> fetch)
    {
        var all = new List<T>();
        int? total = null;
        for (var page = 0; page < MaxPages; page++)
        {
            var offset = page * PageSize;
            var (items, pagination) = await fetch(offset);
            total = pagination?.TotalResults ?? total;
            var count = items?.Count ?? 0;
            if (items is not null) all.AddRange(items);
            if (count == 0) return (all, true, total);
            if (total is { } t ? offset + count >= t : count < PageSize) return (all, true, total);
        }
        return (all, false, total);
    }

    private Task<T> Cached<T>(string key, Func<Task<T>> factory) =>
        _cache.GetOrCreateAsync(key, async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = Ttl;
            return await factory();
        })!;

    public Task<TimeZoneInfo> GetZoneAsync(CancellationToken ct) => Cached("studio:zone", async () =>
    {
        var siteId = int.Parse(_gw.SiteId, System.Globalization.CultureInfo.InvariantCulture);
        var sites = await _gw.ReadAsync(token => _gw.Client.SiteApi.GetSites(new GetSitesOperationRequest
        {
            Authorization = token,
            RequestSiteIds = [siteId],
        }, _gw.SiteHeader, ct), ct);
        var id = sites.Sites?.FirstOrDefault(s => s.Id == siteId)?.TimeZone ?? sites.Sites?.FirstOrDefault()?.TimeZone;
        if (string.IsNullOrWhiteSpace(id))
            throw StudioException.Unavailable("The studio's time zone is not available.");
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            throw StudioException.Unavailable("The studio's time zone could not be understood.", ex);
        }
    });

    public Task<IReadOnlyList<SessionType>> GetSessionTypesAsync(CancellationToken ct) => Cached<IReadOnlyList<SessionType>>("studio:sessiontypes", async () =>
    {
        var (items, complete, _) = await WalkAsync(async offset =>
        {
            var r = await _gw.ReadAsync(token => _gw.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return ((IReadOnlyList<SessionType>?)r.SessionTypes, r.PaginationResponse);
        });
        if (!complete) throw StudioException.Unavailable("The studio's session types could not be read in full.");
        return items;
    });

    public Task<IReadOnlyList<Location>> GetLocationsAsync(CancellationToken ct) => Cached<IReadOnlyList<Location>>("studio:locations", async () =>
    {
        var (items, complete, _) = await WalkAsync(async offset =>
        {
            var r = await _gw.ReadAsync(token => _gw.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return ((IReadOnlyList<Location>?)r.Locations, r.PaginationResponse);
        });
        if (!complete) throw StudioException.Unavailable("The studio's locations could not be read in full.");
        return items;
    });

    public Task<IReadOnlyList<string>> GetReferralTypesAsync(CancellationToken ct) => Cached<IReadOnlyList<string>>("studio:referrals", async () =>
    {
        var r = await _gw.ReadAsync(token => _gw.Client.ClientApi.GetClientReferralTypes(new GetClientReferralTypesOperationRequest
        {
            SiteId = _gw.SiteId,
            Authorization = token,
            RequestIncludeInactive = false,
        }, cancellationToken: ct), ct);
        return (IReadOnlyList<string>)(r.ReferralTypes ?? []);
    });

    public Task<IReadOnlyList<string>> GetRequiredFieldsAsync(CancellationToken ct) => Cached<IReadOnlyList<string>>("studio:requiredfields", async () =>
    {
        var r = await _gw.ReadAsync(token => _gw.Client.ClientApi.GetRequiredClientFields(new GetRequiredClientFieldsRequest
        {
            SiteId = _gw.SiteId,
            Authorization = token,
        }, cancellationToken: ct), ct);
        return (IReadOnlyList<string>)(r.RequiredClientFields ?? []);
    });

    /// <summary>
    /// Mindbody sends most date-times as the studio's wall clock (no offset). Whatever offset the SDK attached is therefore
    /// ignored: the wall clock is placed in the studio's zone.
    /// </summary>
    public static DateTimeOffset AtSite(DateTimeOffset raw, TimeZoneInfo zone) => AtSite(raw.DateTime, zone);

    public static DateTimeOffset AtSite(DateTime wall, TimeZoneInfo zone)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wall))
            wall = wall.AddHours(1);
        var offset = zone.IsAmbiguousTime(wall) ? zone.GetAmbiguousTimeOffsets(wall).Max() : zone.GetUtcOffset(wall);
        return new DateTimeOffset(wall, offset);
    }

    /// <summary>
    /// A date for Mindbody's date-range filters. The SDK writes every value as UTC and Mindbody may read either the date part
    /// of that text or its studio-local conversion; noon of the studio's day gives the same calendar date both ways.
    /// </summary>
    public static DateTimeOffset DayMarker(DateOnly d, TimeZoneInfo zone) => AtSite(d.ToDateTime(new TimeOnly(12, 0)), zone);

    /// <summary>A date of birth: noon UTC keeps the calendar date in any studio time zone.</summary>
    public static DateTimeOffset DateNoonUtc(DateOnly d) => new(d.Year, d.Month, d.Day, 12, 0, 0, TimeSpan.Zero);
}

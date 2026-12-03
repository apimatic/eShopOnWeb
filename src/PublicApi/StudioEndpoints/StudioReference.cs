using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.Models;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The studio's site time zone and the reference data that decides what a caller may supply.</summary>
public class StudioReference
{
    public const int PageSize = 100;
    public const int MaxPages = 10;

    private static readonly TimeSpan ZoneTtl = TimeSpan.FromHours(6);
    private static readonly TimeSpan DataTtl = TimeSpan.FromMinutes(30);

    private readonly MindbodyGateway _gateway;
    private readonly IMemoryCache _cache;

    public StudioReference(MindbodyGateway gateway, IMemoryCache cache)
    {
        _gateway = gateway;
        _cache = cache;
    }

    /// <summary>The site's own zone. Never a cached fixed offset: the offset is looked up per instant (DST).</summary>
    public Task<TimeZoneInfo> GetZoneAsync(CancellationToken ct) =>
        GetOrAddAsync("studio:zone", ZoneTtl, async () =>
        {
            var siteId = int.Parse(_gateway.SiteId, System.Globalization.CultureInfo.InvariantCulture);
            var response = await _gateway.CallAsync(auth => _gateway.Client.SiteApi.GetSites(
                new GetSitesOperationRequest { RequestSiteIds = [siteId], Authorization = auth.Token },
                // GetSites has no SiteId member; the site travels as a header
                new RequestOptions { Headers = [new HeaderParam("SiteId", auth.SiteId)] }, ct), false, ct);
            var name = response.Sites?.FirstOrDefault()?.TimeZone;
            if (string.IsNullOrWhiteSpace(name))
                throw new StudioException(503, "studio-unavailable", "The studio did not report its time zone.");
            try { return TimeZoneInfo.FindSystemTimeZoneById(name); }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                throw new StudioException(503, "studio-unavailable", "The studio's time zone is not known to this server.", ex);
            }
        });

    public Task<IReadOnlyList<Location>> GetLocationsAsync(CancellationToken ct) =>
        GetOrAddAsync<IReadOnlyList<Location>>("studio:locations", DataTtl, async () =>
        {
            var (items, partial, _) = await WalkAsync(async offset =>
            {
                var r = await _gateway.CallAsync(auth => _gateway.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
                {
                    SiteId = auth.SiteId, Authorization = auth.Token, RequestLimit = PageSize, RequestOffset = offset,
                }, null, ct), false, ct);
                return (r.Locations ?? [], r.PaginationResponse?.TotalResults);
            });
            if (partial) throw new StudioException(503, "studio-unavailable", "Too many locations to list.");
            return items;
        });

    public Task<IReadOnlyList<SessionType>> GetSessionTypesAsync(CancellationToken ct) =>
        GetOrAddAsync<IReadOnlyList<SessionType>>("studio:sessiontypes", DataTtl, async () =>
        {
            var (items, partial, _) = await WalkAsync(async offset =>
            {
                var r = await _gateway.CallAsync(auth => _gateway.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
                {
                    SiteId = auth.SiteId, Authorization = auth.Token, RequestOnlineOnly = true,
                    RequestLimit = PageSize, RequestOffset = offset,
                }, null, ct), false, ct);
                return (r.SessionTypes ?? [], r.PaginationResponse?.TotalResults);
            });
            if (partial) throw new StudioException(503, "studio-unavailable", "Too many session types to list.");
            return items;
        });

    public Task<IReadOnlyList<string>> GetReferralTypesAsync(CancellationToken ct) =>
        GetOrAddAsync<IReadOnlyList<string>>("studio:referrals", DataTtl, async () =>
        {
            var r = await _gateway.CallAsync(auth => _gateway.Client.ClientApi.GetClientReferralTypes(
                new GetClientReferralTypesOperationRequest { SiteId = auth.SiteId, Authorization = auth.Token }, null, ct), false, ct);
            return (IReadOnlyList<string>)(r.ReferralTypes ?? []);
        });

    public Task<IReadOnlyList<string>> GetRequiredClientFieldsAsync(CancellationToken ct) =>
        GetOrAddAsync<IReadOnlyList<string>>("studio:requiredfields", DataTtl, async () =>
        {
            var r = await _gateway.CallAsync(auth => _gateway.Client.ClientApi.GetRequiredClientFields(
                new GetRequiredClientFieldsRequest { SiteId = auth.SiteId, Authorization = auth.Token }, null, ct), false, ct);
            return (IReadOnlyList<string>)(r.RequiredClientFields ?? []);
        });

    /// <summary>Walks Limit/Offset pages, at most <see cref="MaxPages"/>; reports whether the walk was cut short.</summary>
    public static async Task<(List<T> Items, bool Partial, int NextOffset)> WalkAsync<T>(
        Func<int, Task<(IReadOnlyList<T> Items, int? Total)>> readPage)
    {
        var all = new List<T>();
        var offset = 0;
        for (var page = 0; page < MaxPages; page++)
        {
            var (items, total) = await readPage(offset);
            all.AddRange(items);
            offset += PageSize;
            if (items.Count == 0 || items.Count < PageSize || (total.HasValue && offset >= total.Value))
                return (all, false, 0);
        }
        return (all, true, offset);
    }

    private async Task<T> GetOrAddAsync<T>(string key, TimeSpan ttl, Func<Task<T>> create)
    {
        if (_cache.TryGetValue(key, out T? cached) && cached is not null) return cached;
        var value = await create();
        _cache.Set(key, value, ttl);
        return value;
    }
}

/// <summary>Instants in the studio's zone, with the offset the zone has at that instant.</summary>
public static class SiteTime
{
    /// <summary>A site-local wall-clock reading (Mindbody sends none with an offset) as a date-time with its UTC offset.</summary>
    public static DateTimeOffset FromWall(DateTime wall, TimeZoneInfo zone)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wall)) wall = wall.AddHours(1);              // spring-forward gap
        var offset = zone.IsAmbiguousTime(wall)
            ? zone.GetAmbiguousTimeOffsets(wall).Max()                      // fall-back overlap: the earlier instant
            : zone.GetUtcOffset(wall);
        return new DateTimeOffset(wall, offset);
    }

    /// <summary>The wall-clock reading Mindbody uses for an instant the caller supplied.</summary>
    public static DateTime ToWall(DateTimeOffset instant, TimeZoneInfo zone) =>
        DateTime.SpecifyKind(TimeZoneInfo.ConvertTime(instant, zone).DateTime, DateTimeKind.Unspecified);

    public static DateTime NowWall(TimeZoneInfo zone) => ToWall(DateTimeOffset.UtcNow, zone);
}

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

/// <summary>
/// What the app needs to know about the studio site: its time zone, the session types and locations it offers, the
/// referral types and the fields a new client must have. Each is read from Mindbody and cached for a while, so a
/// change at the studio is picked up without restarting the app. A failed read is never cached.
/// </summary>
public sealed class StudioSite
{
    private static readonly TimeSpan ZoneTtl = TimeSpan.FromHours(6);
    private static readonly TimeSpan ListTtl = TimeSpan.FromMinutes(15);
    private const int ListPageCap = 20;

    private readonly MindbodyGateway _gw;
    private readonly IMemoryCache _cache;
    private readonly TimeProvider _time;

    public StudioSite(MindbodyGateway gateway, IMemoryCache cache, TimeProvider time)
    {
        _gw = gateway;
        _cache = cache;
        _time = time;
    }

    public DateTimeOffset UtcNow => _time.GetUtcNow();

    public async Task<TimeZoneInfo> GetZoneAsync(CancellationToken ct)
    {
        var id = await _cache.GetOrCreateAsync("studio:zone", async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = ZoneTtl;
            var response = await _gw.ReadAsync((token, options, c) => _gw.Client.SiteApi.GetSites(
                new GetSitesOperationRequest
                {
                    Authorization = token,
                    RequestSiteIds = new[] { _gw.SiteIdNumber },
                }, options, c), ct);
            var site = response.Sites?.FirstOrDefault(s => s.Id == _gw.SiteIdNumber) ?? response.Sites?.FirstOrDefault();
            return site?.TimeZone;
        });

        if (string.IsNullOrWhiteSpace(id))
            throw StudioException.Unavailable("The studio's time zone is not available.");
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            throw StudioException.Unavailable("The studio's time zone is not recognised by the server.", ex);
        }
    }

    public Task<IReadOnlyList<SessionType>> GetSessionTypesAsync(CancellationToken ct) =>
        CachedListAsync<SessionType>("studio:sessiontypes", async () =>
        {
            var (items, truncated) = await _gw.ReadAllPagesAsync<SessionType>(async (token, options, offset, limit, c) =>
            {
                var r = await _gw.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = token,
                    RequestOnlineOnly = true,
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, options, c);
                return (r.SessionTypes, r.PaginationResponse);
            }, ListPageCap, ct);
            // Validating against a partial list would wrongly reject valid ids, so a cut-short list is an error.
            return truncated ? null : items;
        });

    public Task<IReadOnlyList<MindbodyPublicApi.Models.Location>> GetLocationsAsync(CancellationToken ct) =>
        CachedListAsync<MindbodyPublicApi.Models.Location>("studio:locations", async () =>
        {
            var (items, truncated) = await _gw.ReadAllPagesAsync<MindbodyPublicApi.Models.Location>(
                async (token, options, offset, limit, c) =>
                {
                    var r = await _gw.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
                    {
                        SiteId = _gw.SiteId,
                        Authorization = token,
                        RequestLimit = limit,
                        RequestOffset = offset,
                    }, options, c);
                    return (r.Locations, r.PaginationResponse);
                }, ListPageCap, ct);
            return truncated ? null : items;
        });

    public Task<IReadOnlyList<string>> GetReferralTypesAsync(CancellationToken ct) =>
        CachedListAsync<string>("studio:referrals", async () =>
        {
            var r = await _gw.ReadAsync((token, options, c) => _gw.Client.ClientApi.GetClientReferralTypes(
                new GetClientReferralTypesOperationRequest { SiteId = _gw.SiteId, Authorization = token }, options, c), ct);
            return r.ReferralTypes?.ToList() ?? new List<string>();
        });

    public Task<IReadOnlyList<string>> GetRequiredClientFieldsAsync(CancellationToken ct) =>
        CachedListAsync<string>("studio:requiredfields", async () =>
        {
            var r = await _gw.ReadAsync((token, options, c) => _gw.Client.ClientApi.GetRequiredClientFields(
                new GetRequiredClientFieldsRequest { SiteId = _gw.SiteId, Authorization = token }, options, c), ct);
            return r.RequiredClientFields?.ToList() ?? new List<string>();
        });

    private async Task<IReadOnlyList<T>> CachedListAsync<T>(string key, Func<Task<List<T>?>> load)
    {
        var list = await _cache.GetOrCreateAsync(key, async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = ListTtl;
            var loaded = await load();
            if (loaded is null)
            {
                // Do not cache a partial answer.
                entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMilliseconds(1);
                return null;
            }
            return loaded;
        });
        if (list is null)
            throw StudioException.Unavailable("The studio's list is too long to read completely right now.");
        return list;
    }

    // ---- time helpers -------------------------------------------------------------------------------------------

    /// <summary>
    /// Mindbody sends class, availability and appointment times as the studio's local wall-clock time with no UTC
    /// offset; the SDK reads such a value as UTC. The clock reading is therefore re-attached to the studio's zone.
    /// A value that arrives with a real offset is converted instead.
    /// </summary>
    public static DateTimeOffset FromProvider(DateTimeOffset value, TimeZoneInfo zone)
    {
        if (value.Offset != TimeSpan.Zero)
            return TimeZoneInfo.ConvertTime(value, zone);
        return LocalToOffset(value.DateTime, zone) ?? TimeZoneInfo.ConvertTime(value, zone);
    }

    /// <summary>A wall-clock time in the studio's zone, with its offset. Null when that time does not exist (DST gap).</summary>
    public static DateTimeOffset? LocalToOffset(DateTime local, TimeZoneInfo zone)
    {
        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(local))
            return null;
        // An ambiguous time (clocks going back) takes the earlier of its two instants.
        var offset = zone.IsAmbiguousTime(local)
            ? zone.GetAmbiguousTimeOffsets(local).Max()
            : zone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset);
    }

    public static DateTimeOffset ToSite(DateTimeOffset instant, TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(instant, zone);

    /// <summary>
    /// A calendar day as a request parameter. Mindbody converts a value that carries an offset into the studio's zone
    /// before taking its date, so the day is sent as midnight with the STUDIO's own offset: sending it as UTC midnight
    /// would be read as the previous evening.
    /// </summary>
    public static DateTimeOffset DateParam(DateOnly day, TimeZoneInfo zone) => StartOfDay(day, zone);

    public DateOnly Today(TimeZoneInfo zone) => DateOnly.FromDateTime(ToSite(UtcNow, zone).DateTime);

    /// <summary>The first instant of a calendar day in the studio's zone (a DST day may start after 00:00).</summary>
    public static DateTimeOffset StartOfDay(DateOnly day, TimeZoneInfo zone)
    {
        var local = day.ToDateTime(TimeOnly.MinValue);
        while (true)
        {
            var o = LocalToOffset(local, zone);
            if (o is not null)
                return o.Value;
            local = local.AddMinutes(30);
        }
    }
}

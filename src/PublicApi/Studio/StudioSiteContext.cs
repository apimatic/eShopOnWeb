using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Slow-changing studio facts (site time zone, locations, session types, referral types, required client fields).
/// Cached with a time-to-live, never for the life of the process, so a long-running app picks up studio changes.
/// Booking-time validations never read from here except for these reference lists.
/// </summary>
public class StudioSiteContext
{
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(30);

    private readonly MindbodyGateway _gateway;
    private readonly IMemoryCache _cache;

    public StudioSiteContext(MindbodyGateway gateway, IMemoryCache cache)
    {
        _gateway = gateway;
        _cache = cache;
    }

    public Task<TimeZoneInfo> TimeZoneAsync(CancellationToken ct) => Cached("studio:tz", async () =>
    {
        var sites = await _gateway.ReadAsync((c, t) => _gateway.Client.SiteApi.GetSites(new GetSitesOperationRequest
        {
            RequestSiteIds = [int.Parse(_gateway.SiteId, System.Globalization.CultureInfo.InvariantCulture)],
            Authorization = c.Token,
        // GetSites has no SiteId member: without the header the studio answers DeniedAccess, so it goes in per call.
        }, c.Options with { Headers = [new MindbodyPublicApi.Core.Models.HeaderParam("SiteId", _gateway.SiteId)] }, t), ct);

        var id = sites.Sites?.FirstOrDefault()?.TimeZone;
        if (!string.IsNullOrWhiteSpace(id))
        {
            if (TryFind(id, out var tz)) return tz!;
            if (TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out var iana) && TryFind(iana!, out tz)) return tz!;
            if (TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out var win) && TryFind(win!, out tz)) return tz!;
        }

        throw new StudioException(HttpStatusCode.ServiceUnavailable, "The studio's time zone could not be determined; try again later.");
    });

    public Task<IReadOnlyList<Location>> LocationsAsync(CancellationToken ct) => Cached("studio:locations", async () =>
    {
        var all = await _gateway.ReadAllAsync(
            (c, offset, limit, t) => _gateway.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                RequestLimit = limit, RequestOffset = offset, SiteId = _gateway.SiteId, Authorization = c.Token,
            }, c.Options, t),
            p => p.Locations, p => p.PaginationResponse?.TotalResults, ct);
        return (IReadOnlyList<Location>)all;
    });

    /// <summary>Session types offered to online shoppers.</summary>
    public Task<IReadOnlyList<SessionType>> SessionTypesAsync(CancellationToken ct) => Cached("studio:sessiontypes", async () =>
    {
        var all = await _gateway.ReadAllAsync(
            (c, offset, limit, t) => _gateway.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                RequestOnlineOnly = true, RequestLimit = limit, RequestOffset = offset,
                SiteId = _gateway.SiteId, Authorization = c.Token,
            }, c.Options, t),
            p => p.SessionTypes, p => p.PaginationResponse?.TotalResults, ct);
        return (IReadOnlyList<SessionType>)all;
    });

    public Task<IReadOnlyList<string>> ReferralTypesAsync(CancellationToken ct) => Cached("studio:referrals", async () =>
    {
        var r = await _gateway.ReadAsync((c, t) => _gateway.Client.ClientApi.GetClientReferralTypes(new GetClientReferralTypesOperationRequest
        {
            SiteId = _gateway.SiteId, Authorization = c.Token,
        }, c.Options, t), ct);
        return r.ReferralTypes ?? [];
    });

    public Task<IReadOnlyList<string>> RequiredClientFieldsAsync(CancellationToken ct) => Cached("studio:requiredfields", async () =>
    {
        var r = await _gateway.ReadAsync((c, t) => _gateway.Client.ClientApi.GetRequiredClientFields(new GetRequiredClientFieldsRequest
        {
            SiteId = _gateway.SiteId, Authorization = c.Token,
        }, c.Options, t), ct);
        return r.RequiredClientFields ?? [];
    });

    private async Task<T> Cached<T>(string key, Func<Task<T>> load)
    {
        if (_cache.TryGetValue(key, out T? hit) && hit is not null) return hit;
        var value = await load();
        _cache.Set(key, value, Ttl);
        return value;
    }

    private static bool TryFind(string id, out TimeZoneInfo? tz)
    {
        try { tz = TimeZoneInfo.FindSystemTimeZoneById(id); return true; }
        catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException) { tz = null; return false; }
    }
}

/// <summary>Studio times always leave the API as ISO-8601 with the studio's UTC offset for that date.</summary>
public static class StudioTime
{
    /// <summary>
    /// Normalises a time read from the SDK. When the wire carried no offset, the SDK parsed the wall-clock in the
    /// server's zone, so the wall-clock is taken as studio-local; otherwise it is a real instant.
    /// </summary>
    public static DateTimeOffset ToSite(DateTimeOffset value, bool wireLackedOffset, TimeZoneInfo site) =>
        wireLackedOffset ? FromLocal(value.DateTime, site) : TimeZoneInfo.ConvertTime(value, site);

    public static DateTimeOffset FromLocal(DateTime wall, TimeZoneInfo site)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (site.IsInvalidTime(wall)) wall = wall.AddHours(1);
        var offset = site.IsAmbiguousTime(wall) ? site.GetAmbiguousTimeOffsets(wall).Max() : site.GetUtcOffset(wall);
        return new DateTimeOffset(wall, offset);
    }

    public static DateOnly Today(TimeZoneInfo site, TimeProvider time) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(time.GetUtcNow(), site).DateTime);
}

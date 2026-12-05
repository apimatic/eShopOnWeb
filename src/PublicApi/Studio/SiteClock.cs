using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.Models;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Holds the studio time zone for the whole process; it is re-read every few hours.</summary>
public class SiteZoneCache
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(6);
    public TimeZoneInfo? Zone;
    public DateTimeOffset LoadedAt;
    public readonly SemaphoreSlim Gate = new(1, 1);
}

/// <summary>
/// Mindbody sends class and appointment times as site wall-clock strings without an offset. Everything the
/// app returns goes through here so it carries the studio's own UTC offset.
/// </summary>
public class SiteClock
{
    private readonly MindbodyGateway _gateway;
    private readonly SiteZoneCache _cache;

    public SiteClock(MindbodyGateway gateway, SiteZoneCache cache)
    {
        _gateway = gateway;
        _cache = cache;
    }

    public async Task<TimeZoneInfo> ZoneAsync(CancellationToken ct)
    {
        var zone = _cache.Zone;
        if (zone is not null && DateTimeOffset.UtcNow - _cache.LoadedAt < SiteZoneCache.Lifetime)
            return zone;

        await _cache.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_cache.Zone is not null && DateTimeOffset.UtcNow - _cache.LoadedAt < SiteZoneCache.Lifetime)
                return _cache.Zone;

            var siteId = int.TryParse(_gateway.SiteId, out var id) ? id : 0;
            var response = await _gateway.ReadAsync((token, opts, c) => _gateway.Client.SiteApi.GetSites(
                new GetSitesOperationRequest
                {
                    RequestSiteIds = new List<int> { siteId },
                    Authorization = token,
                }, // GetSites has no SiteId member, so the site is named in a header; without it the staff token is
                   // judged against the SDK's default site and refused.
                (opts ?? new RequestOptions()) with { Headers = new[] { new HeaderParam("SiteId", _gateway.SiteId) } },
                c), ct).ConfigureAwait(false);

            var name = response.Sites?.Count > 0 ? response.Sites[0].TimeZone : null;
            if (string.IsNullOrWhiteSpace(name))
                throw new StudioException(502, "The studio's time zone is unknown.");
            try
            {
                _cache.Zone = TimeZoneInfo.FindSystemTimeZoneById(name);
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                throw new StudioException(502, "The studio's time zone is not recognised.", inner: ex);
            }

            _cache.LoadedAt = DateTimeOffset.UtcNow;
            return _cache.Zone;
        }
        finally
        {
            _cache.Gate.Release();
        }
    }

    /// <summary>Wall-clock value of a Mindbody time, ignoring whatever offset the JSON parser attached.</summary>
    public static DateTime Wall(DateTimeOffset value) => value.DateTime;

    /// <summary>The Mindbody wall-clock time as an instant with the studio's offset for that moment.</summary>
    public static DateTimeOffset ToSite(DateTime wall, TimeZoneInfo zone)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wall))
            wall = wall.AddHours(1);
        return new DateTimeOffset(wall, zone.GetUtcOffset(wall));
    }

    public static DateTimeOffset ToSite(DateTimeOffset mindbodyTime, TimeZoneInfo zone) => ToSite(Wall(mindbodyTime), zone);

    public static DateOnly Today(TimeZoneInfo zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime);

    /// <summary>
    /// A date as a query value: noon at the studio, which Mindbody compares by calendar date only. Midnight
    /// UTC would land on the previous day in the studio zone.
    /// </summary>
    public static DateTimeOffset DateParam(DateOnly date, TimeZoneInfo zone) => ToSite(date.ToDateTime(new TimeOnly(12, 0)), zone);
}

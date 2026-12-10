using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.Models;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The studio's own time zone (from Mindbody's site record). Mindbody returns class and availability times as
/// wall-clock values in the site's zone, with no offset; every time this app hands out carries the site's UTC offset.
/// </summary>
public sealed class SiteClock
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(6);

    private readonly MindbodyGateway _gateway;
    private readonly ILogger<SiteClock> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private (TimeZoneInfo Zone, DateTimeOffset LoadedAt)? _cached;

    public SiteClock(MindbodyGateway gateway, ILogger<SiteClock> logger)
    {
        _gateway = gateway;
        _logger = logger;
    }

    public async Task<TimeZoneInfo> ZoneAsync(CancellationToken ct)
    {
        if (_cached is { } c && DateTimeOffset.UtcNow - c.LoadedAt < Lifetime) return c.Zone;
        await _gate.WaitAsync(ct);
        try
        {
            if (_cached is { } c2 && DateTimeOffset.UtcNow - c2.LoadedAt < Lifetime) return c2.Zone;
            var response = await _gateway.Read(call => call.Client.SiteApi.GetSites(
                new GetSitesOperationRequest
                {
                    Authorization = call.Token,
                    RequestSiteIds = int.TryParse(call.SiteId, out var id) ? [id] : null,
                },
                // The SDK's GetSites request has no SiteId member, yet Mindbody rejects the staff token without the header.
                new RequestOptions { Headers = [new HeaderParam("SiteId", call.SiteId)] },
                call.Ct), ct);

            var id2 = response.Sites?.FirstOrDefault(s => s.TimeZone is not null)?.TimeZone;
            TimeZoneInfo zone;
            if (id2 is not null && TryFind(id2, out var found))
            {
                zone = found!;
            }
            else
            {
                _logger.LogWarning("Studio time zone {TimeZone} is not known on this host; falling back to UTC offsets.", id2);
                zone = TimeZoneInfo.Utc;
            }
            _cached = (zone, DateTimeOffset.UtcNow);
            return zone;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static bool TryFind(string id, out TimeZoneInfo? zone)
    {
        try
        {
            zone = TimeZoneInfo.FindSystemTimeZoneById(id);
            return true;
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            zone = null;
            return false;
        }
    }

    /// <summary>A Mindbody wall-clock value (site local, no offset) as a moment carrying the site's offset.</summary>
    public static DateTimeOffset FromSiteWallClock(DateTime wall, TimeZoneInfo zone)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wall)) wall = wall.AddHours(1);
        return new DateTimeOffset(wall, zone.GetUtcOffset(wall));
    }

    /// <summary>The same instant expressed with the site's offset.</summary>
    public static DateTimeOffset ToSite(DateTimeOffset instant, TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(instant, zone);

    public static DateTime SiteToday(TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).Date;
}

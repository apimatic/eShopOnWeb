using System;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The studio time zone, read from Mindbody (GetSites) and refreshed on a TTL so a process that runs for weeks
/// follows DST and configuration changes. Every time returned to the app is rendered with the zone UTC offset.
/// </summary>
public class SiteClock
{
    private static readonly TimeSpan Ttl = TimeSpan.FromHours(1);
    private readonly StudioGateway _gateway;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private TimeZoneInfo? _zone;
    private DateTime _fetchedUtc;

    public SiteClock(StudioGateway gateway) => _gateway = gateway;

    public async Task<TimeZoneInfo> ZoneAsync(CancellationToken ct)
    {
        if (_zone is not null && DateTime.UtcNow - _fetchedUtc < Ttl) return _zone;
        await _lock.WaitAsync(ct);
        try
        {
            if (_zone is not null && DateTime.UtcNow - _fetchedUtc < Ttl) return _zone;
            try
            {
                var id = await _gateway.GetSiteTimeZoneIdAsync(ct);
                _zone = TimeZoneInfo.FindSystemTimeZoneById(id);
                _fetchedUtc = DateTime.UtcNow;
            }
            catch (Exception ex) when (_zone is not null && ex is not OperationCanceledException)
            {
                // Keep serving the last known zone rather than failing every request while the refresh is down.
                _fetchedUtc = DateTime.UtcNow - Ttl + TimeSpan.FromMinutes(1);
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                throw new StudioException(HttpStatusCode.ServiceUnavailable, "The studio time zone could not be resolved.", inner: ex);
            }
            return _zone!;
        }
        finally { _lock.Release(); }
    }

    /// <summary>Studio-local "now".</summary>
    public async Task<DateTime> NowAsync(CancellationToken ct) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, await ZoneAsync(ct));

    /// <summary>A studio wall-clock time as an instant with the studio UTC offset.</summary>
    public static DateTimeOffset Offset(TimeZoneInfo zone, DateTime wall)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wall)) wall = wall.AddHours(1);
        var offset = zone.IsAmbiguousTime(wall) ? zone.GetAmbiguousTimeOffsets(wall).Max() : zone.GetUtcOffset(wall);
        return new DateTimeOffset(wall, offset);
    }

    /// <summary>
    /// Mindbody returns class and availability times as the studio wall clock with no offset; the SDK DateTimeOffset
    /// carries a made-up offset, so only the wall-clock part is trusted.
    /// </summary>
    public static DateTimeOffset FromWall(TimeZoneInfo zone, DateTimeOffset sdkValue) => Offset(zone, sdkValue.DateTime);
}

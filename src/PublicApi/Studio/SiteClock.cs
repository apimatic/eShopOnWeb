using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The studio's own time. Mindbody reports class and session times as the site's wall clock
/// with no offset; the SDK reads such a value as UTC, so its clock reading IS the site wall clock.
/// Everything this app returns carries the site's real UTC offset for that date.
/// </summary>
public sealed class SiteClock
{
    private static readonly TimeSpan CacheFor = TimeSpan.FromHours(24);

    private readonly MindbodyGateway _gateway;
    private readonly TimeProvider _time;
    private TimeZoneInfo? _zone;
    private DateTimeOffset _loadedAt;
    private readonly SemaphoreSlim _lock = new(1, 1);

    public SiteClock(MindbodyGateway gateway, TimeProvider time)
    {
        _gateway = gateway;
        _time = time;
    }

    public async Task<TimeZoneInfo> GetZoneAsync(CancellationToken ct)
    {
        var zone = _zone;
        if (zone != null && _time.GetUtcNow() - _loadedAt < CacheFor) return zone;

        await _lock.WaitAsync(ct);
        try
        {
            if (_zone != null && _time.GetUtcNow() - _loadedAt < CacheFor) return _zone;

            var siteId = int.Parse(_gateway.SiteId);
            var response = await _gateway.ReadAsync("GetSites", true, (token, c) => _gateway.Client.SiteApi.GetSites(
                new MindbodyPublicApi.Requests.SiteApi.GetSitesOperationRequest { Authorization = token, RequestSiteIds = new[] { siteId } },
                // GetSites has no SiteId member, but with a staff token the studio wants the SiteId header
                new MindbodyPublicApi.Core.RequestOptions
                {
                    Headers = new[] { new MindbodyPublicApi.Core.Models.HeaderParam("SiteId", _gateway.SiteId) },
                },
                cancellationToken: c), ct);
            var id = response.Sites?.FirstOrDefault(s => s.Id == siteId)?.TimeZone ?? response.Sites?.FirstOrDefault()?.TimeZone;
            if (string.IsNullOrWhiteSpace(id))
                throw StudioException.Dependency("studio_timezone_unknown", "The studio did not report its time zone.");
            _zone = Resolve(id);
            _loadedAt = _time.GetUtcNow();
            return _zone;
        }
        finally
        {
            _lock.Release();
        }
    }

    private static TimeZoneInfo Resolve(string id)
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (TimeZoneNotFoundException)
        {
            if (TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out var windows))
                return TimeZoneInfo.FindSystemTimeZoneById(windows);
            throw StudioException.Dependency("studio_timezone_unknown", "The studio's time zone is not known to this server.");
        }
        catch (InvalidTimeZoneException)
        {
            throw StudioException.Dependency("studio_timezone_unknown", "The studio's time zone is not known to this server.");
        }
    }

    /// <summary>The current wall clock at the studio.</summary>
    public async Task<DateTime> NowAsync(CancellationToken ct)
    {
        var zone = await GetZoneAsync(ct);
        return TimeZoneInfo.ConvertTime(_time.GetUtcNow(), zone).DateTime;
    }

    /// <summary>Interprets a time Mindbody reported (site wall clock, read by the SDK as UTC) at the studio's offset.</summary>
    public static DateTimeOffset? FromWire(DateTimeOffset? wire, TimeZoneInfo zone)
        => wire is null ? null : WallToOffset(DateTime.SpecifyKind(wire.Value.UtcDateTime, DateTimeKind.Unspecified), zone);

    /// <summary>Wall clock at the studio to a date-time with the studio's real offset on that date.</summary>
    public static DateTimeOffset WallToOffset(DateTime wall, TimeZoneInfo zone)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wall)) // spring-forward gap: take the first valid time after it
            wall = wall.AddHours(1);
        var offset = zone.IsAmbiguousTime(wall)
            ? zone.GetAmbiguousTimeOffsets(wall).Max() // earlier of the two instants
            : zone.GetUtcOffset(wall);
        return new DateTimeOffset(wall, offset);
    }

    /// <summary>Wall clock of an instant at the studio.</summary>
    public static DateTime ToWall(DateTimeOffset instant, TimeZoneInfo zone)
        => TimeZoneInfo.ConvertTime(instant, zone).DateTime;

    /// <summary>
    /// A calendar date as a query value. The SDK writes dates as UTC instants and Mindbody converts them to the
    /// studio's time zone, so the date is sent as the instant of noon at the studio: it lands on the same
    /// calendar day in every zone.
    /// </summary>
    public static DateTimeOffset DateParam(DateTime date, TimeZoneInfo zone)
        => WallToOffset(date.Date.AddHours(12), zone).ToUniversalTime();

    public async Task<DateTimeOffset> DateParamAsync(DateTime date, CancellationToken ct)
        => DateParam(date, await GetZoneAsync(ct));
}

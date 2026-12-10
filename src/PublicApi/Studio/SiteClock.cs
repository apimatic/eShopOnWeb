using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The studio's own clock. Mindbody returns wall-clock times of the site without an offset (the SDK would stamp them
/// with the offset of whatever machine runs the app), so every time the app returns is rebuilt here from the site's
/// time zone, with the offset that applies on THAT date (daylight saving included). The zone is cached for an hour;
/// offsets are never cached.
/// </summary>
public sealed class SiteClock
{
    private static readonly TimeSpan ZoneTtl = TimeSpan.FromHours(1);

    private readonly MindbodyGateway _gateway;
    private readonly TimeProvider _time;
    private readonly ILogger<SiteClock> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private TimeZoneInfo? _zone;
    private DateTimeOffset _fetchedAt;

    public SiteClock(MindbodyGateway gateway, TimeProvider time, ILogger<SiteClock> logger)
    {
        _gateway = gateway;
        _time = time;
        _logger = logger;
    }

    public DateTimeOffset UtcNow => _time.GetUtcNow();

    public async Task<TimeZoneInfo> GetZoneAsync(CancellationToken ct)
    {
        var zone = _zone;
        if (zone is not null && _time.GetUtcNow() - _fetchedAt < ZoneTtl)
        {
            return zone;
        }

        await _lock.WaitAsync(ct);
        try
        {
            if (_zone is not null && _time.GetUtcNow() - _fetchedAt < ZoneTtl)
            {
                return _zone;
            }

            try
            {
                var response = await _gateway.Call((auth, c) => _gateway.Client.SiteApi.GetSites(new()
                {
                    Authorization = auth,
                    RequestSiteIds = new[] { int.Parse(_gateway.SiteId, System.Globalization.CultureInfo.InvariantCulture) },
                }, _gateway.SiteHeader, c), ct);

                var id = response.Sites?.FirstOrDefault()?.TimeZone;
                if (string.IsNullOrWhiteSpace(id))
                {
                    throw new StudioException(503, "The studio's time zone is not known.");
                }

                _zone = Resolve(id);
                _fetchedAt = _time.GetUtcNow();
            }
            catch (StudioException) when (_zone is not null)
            {
                // Keep serving with the zone we already know rather than failing every request.
                _logger.LogWarning("Could not refresh the studio time zone; using the cached one.");
                _fetchedAt = _time.GetUtcNow() - ZoneTtl + TimeSpan.FromMinutes(1);
            }

            return _zone ?? throw new StudioException(503, "The studio's time zone is not known.");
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
            if (TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out var windowsId) && windowsId is not null)
            {
                return TimeZoneInfo.FindSystemTimeZoneById(windowsId);
            }

            throw new StudioException(503, "The studio's time zone is not supported by this server.");
        }
        catch (InvalidTimeZoneException)
        {
            throw new StudioException(503, "The studio's time zone is not supported by this server.");
        }
    }

    public async Task<DateOnly> TodayAsync(CancellationToken ct)
    {
        var zone = await GetZoneAsync(ct);
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_time.GetUtcNow(), zone).DateTime);
    }

    /// <summary>The site wall-clock time as an instant with the offset valid for that moment.</summary>
    public static DateTimeOffset FromWall(TimeZoneInfo zone, DateTime wall)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wall))
        {
            wall = wall.AddHours(1); // inside a spring-forward gap: the time does not exist, use the first one after it
        }

        return new DateTimeOffset(wall, zone.GetUtcOffset(wall));
    }

    /// <summary>An instant expressed with the site offset valid at that instant.</summary>
    public static DateTimeOffset FromInstant(TimeZoneInfo zone, DateTimeOffset instant)
        => TimeZoneInfo.ConvertTime(instant, zone);

    /// <summary>
    /// A time Mindbody returned. The wire carries the site's wall-clock time; whatever offset the SDK parsed it
    /// with belongs to the machine, so only the clock reading is used.
    /// </summary>
    public static DateTimeOffset FromWire(TimeZoneInfo zone, DateTimeOffset wire) => FromWall(zone, wire.DateTime);
}

using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The studio's own time zone (from Mindbody's site record), refreshed on a timer so a changed zone is picked up without a
/// restart. Every "today", every date-only input and every time handed to the app goes through it.
/// </summary>
public class SiteClock
{
    private static readonly TimeSpan Ttl = TimeSpan.FromHours(6);

    private readonly MindbodyGateway _gateway;
    private readonly TimeProvider _time;
    private readonly ILogger<SiteClock> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private TimeZoneInfo? _zone;
    private DateTimeOffset _loadedAt;

    public SiteClock(MindbodyGateway gateway, TimeProvider time, ILogger<SiteClock> logger)
    {
        _gateway = gateway;
        _time = time;
        _logger = logger;
    }

    public async Task<TimeZoneInfo> GetZoneAsync(CancellationToken ct)
    {
        var zone = _zone;
        if (zone is not null && _time.GetUtcNow() - _loadedAt < Ttl) return zone;

        await _gate.WaitAsync(ct);
        try
        {
            if (_zone is not null && _time.GetUtcNow() - _loadedAt < Ttl) return _zone;
            try
            {
                var response = await _gateway.AnonymousAsync(opts => _gateway.Api.SiteApi.GetSites(
                    new GetSitesOperationRequest { RequestSiteIds = [int.Parse(_gateway.SiteId)], Authorization = "unused" }, opts, ct));
                var id = response.Sites?.FirstOrDefault()?.TimeZone;
                if (string.IsNullOrWhiteSpace(id))
                    throw new StudioException(424, "studio_timezone_unavailable", "The studio's time zone is not known.");
                try
                {
                    _zone = TimeZoneInfo.FindSystemTimeZoneById(id);
                }
                catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
                {
                    throw new StudioException(424, "studio_timezone_unavailable", "The studio's time zone is not known.", inner: ex);
                }
                _loadedAt = _time.GetUtcNow();
            }
            catch (StudioException ex) when (_zone is not null)
            {
                // keep the last good zone; try again after a short pause instead of on every request
                _logger.LogWarning(ex, "Could not refresh the studio time zone; keeping the last known one");
                _loadedAt = _time.GetUtcNow() - Ttl + TimeSpan.FromMinutes(5);
            }
            return _zone!;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The studio's wall-clock "now".</summary>
    public async Task<DateTime> NowAsync(CancellationToken ct)
        => TimeZoneInfo.ConvertTime(_time.GetUtcNow(), await GetZoneAsync(ct)).DateTime;

    public async Task<DateOnly> TodayAsync(CancellationToken ct) => DateOnly.FromDateTime(await NowAsync(ct));

    /// <summary>Mindbody's times are wall-clock in the studio's zone; the SDK stamps its host's offset on them, which is ignored.</summary>
    public static DateTime Wall(DateTimeOffset fromMindbody) => fromMindbody.DateTime;

    /// <summary>ISO-8601 date-time with the studio's UTC offset valid at that wall-clock time.</summary>
    public static string Format(DateTime wall, TimeZoneInfo zone)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        var offset = zone.GetUtcOffset(wall);
        return new DateTimeOffset(wall, offset).ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// A calendar day as the value Mindbody reads. Mindbody converts a sent instant into the studio's zone and takes its date, so the
    /// day goes as the instant of the studio's midnight (sending UTC midnight would land on the previous day west of Greenwich).
    /// </summary>
    public static DateTimeOffset DayParam(DateOnly day, TimeZoneInfo zone) => WallParam(day.ToDateTime(TimeOnly.MinValue), zone);

    /// <summary>
    /// A wall-clock value for the fields Mindbody reads as written (an appointment's start, a date of birth): the wall clock rides
    /// in the UTC slot and is not converted. (Verified against the sandbox: these writes take the wall time, the date filters take instants.)
    /// </summary>
    public static DateTimeOffset WallAsUtc(DateTime wall) => new(DateTime.SpecifyKind(wall, DateTimeKind.Unspecified), TimeSpan.Zero);

    private static DateTimeOffset WallParam(DateTime wall, TimeZoneInfo zone)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        return new DateTimeOffset(wall, zone.GetUtcOffset(wall));
    }
}

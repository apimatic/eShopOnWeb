using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The studio's clock. Mindbody times arrive as the site's wall-clock time with no offset (the SDK reads
/// such a value as UTC), so the wall clock is taken from the parsed value and given the site's real offset.
/// </summary>
public sealed class SiteZone
{
    private readonly TimeZoneInfo _zone;
    private readonly TimeProvider _time;

    public SiteZone(TimeZoneInfo zone, TimeProvider time)
    {
        _zone = zone;
        _time = time;
    }

    public DateTimeOffset Now => TimeZoneInfo.ConvertTime(_time.GetUtcNow(), _zone);

    public DateOnly Today => DateOnly.FromDateTime(Now.DateTime);

    /// <summary>A site wall-clock time as an instant with the site's UTC offset at that moment.</summary>
    public DateTimeOffset At(DateTime wall)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (_zone.IsInvalidTime(wall))
        {
            wall = wall.AddHours(1);
        }
        return new DateTimeOffset(wall, _zone.GetUtcOffset(wall));
    }

    /// <summary>
    /// An instant that Mindbody reads as this studio calendar day: it compares dates on the studio's clock,
    /// so the day's midday there stays on the day whatever the offset.
    /// </summary>
    public DateTimeOffset DayInstant(DateOnly day) => At(day.ToDateTime(new TimeOnly(12, 0)));

    public bool IsValid(DateTime wall) => !_zone.IsInvalidTime(DateTime.SpecifyKind(wall, DateTimeKind.Unspecified));

    /// <summary>A Mindbody wall-clock value (parsed by the SDK as if UTC) as an instant with the site's offset.</summary>
    public DateTimeOffset FromApi(DateTimeOffset parsed) => At(parsed.DateTime);

    /// <summary>The wall-clock time at the studio for an instant the caller sent.</summary>
    public DateTime ToWall(DateTimeOffset instant) => TimeZoneInfo.ConvertTime(instant, _zone).DateTime;

    /// <summary>A wall-clock time written as the SDK sends it (offset 0), so the studio reads the same clock time.</summary>
    public static DateTimeOffset ForApi(DateTime wall) =>
        new(DateTime.SpecifyKind(wall, DateTimeKind.Unspecified), TimeSpan.Zero);
}

public sealed class SiteClock
{
    private readonly MindbodyGateway _gateway;
    private readonly TimeProvider _time;
    private SiteZone? _zone;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public SiteClock(MindbodyGateway gateway, TimeProvider? time = null)
    {
        _gateway = gateway;
        _time = time ?? TimeProvider.System;
    }

    public async Task<SiteZone> GetAsync(CancellationToken ct)
    {
        if (_zone is { } known)
        {
            return known;
        }

        await _gate.WaitAsync(ct);
        try
        {
            if (_zone is { } again)
            {
                return again;
            }

            var id = await _gateway.GetSiteTimeZoneAsync(ct);
            TimeZoneInfo tz;
            try
            {
                tz = TimeZoneInfo.FindSystemTimeZoneById(id ?? "");
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException or ArgumentException)
            {
                throw new StudioException(502, "The studio's time zone could not be determined.", ex);
            }
            return _zone = new SiteZone(tz, _time);
        }
        finally
        {
            _gate.Release();
        }
    }
}

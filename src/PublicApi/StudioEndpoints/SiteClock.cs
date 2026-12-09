using System;
using System.Linq;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// All date maths of the studio happen in the studio site's own time zone (Mindbody <c>Site.TimeZone</c>),
/// never in the server's zone and never in UTC.
/// </summary>
public sealed class SiteClock
{
    private readonly TimeProvider _time;

    public SiteClock(TimeZoneInfo zone, TimeProvider time)
    {
        Zone = zone;
        _time = time;
    }

    public TimeZoneInfo Zone { get; }

    public DateTimeOffset Now => TimeZoneInfo.ConvertTime(_time.GetUtcNow(), Zone);

    public DateOnly Today => DateOnly.FromDateTime(Now.DateTime);

    /// <summary>The instant of a site-local wall-clock time, with the offset that applies on that date (DST aware).</summary>
    public DateTimeOffset At(DateTime wallClock)
    {
        var wall = DateTime.SpecifyKind(wallClock, DateTimeKind.Unspecified);
        if (Zone.IsInvalidTime(wall))
        {
            // Spring-forward gap: the wall-clock time does not exist; the same elapsed time later does.
            wall = wall.AddHours(1);
        }
        return new DateTimeOffset(wall, OffsetOf(wall));
    }

    public DateTimeOffset At(DateOnly day, TimeOnly time) => At(day.ToDateTime(time));

    /// <summary>The site-local midnight starting a day.</summary>
    public DateTimeOffset StartOfDay(DateOnly day) => At(day, TimeOnly.MinValue);

    /// <summary>Null when the wall-clock time does not exist on that day (spring-forward gap).</summary>
    public DateTimeOffset? TryAt(DateOnly day, TimeOnly time)
    {
        var wall = day.ToDateTime(time);
        return Zone.IsInvalidTime(wall) ? null : At(wall);
    }

    /// <summary>The same instant expressed with the offset the site has at that instant.</summary>
    public DateTimeOffset FromInstant(DateTimeOffset instant) => TimeZoneInfo.ConvertTime(instant, Zone);

    private TimeSpan OffsetOf(DateTime wall)
    {
        if (Zone.IsAmbiguousTime(wall))
        {
            // Fall-back overlap: use the first occurrence (the daylight-saving one).
            return Zone.GetAmbiguousTimeOffsets(wall).Max();
        }
        return Zone.GetUtcOffset(wall);
    }
}

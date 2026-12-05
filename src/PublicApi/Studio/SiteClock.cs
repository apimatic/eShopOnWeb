using System;
using System.Globalization;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Everything the studio calls "local" is the site's time zone. Mindbody returns class and visit times as offset-less
/// site-local strings (the SDK gives them an arbitrary offset, so only the wall clock of the parsed value is meaningful: it is the site-local clock) while
/// availabilities carry a real offset. This type turns both into ISO-8601 date-times with a numeric UTC offset.
/// </summary>
public sealed class SiteClock
{
    public TimeZoneInfo Zone { get; }
    private readonly TimeProvider _time;

    public SiteClock(TimeZoneInfo zone, TimeProvider time)
    {
        Zone = zone;
        _time = time;
    }

    public DateTimeOffset UtcNow => _time.GetUtcNow();

    public DateTime LocalNow => TimeZoneInfo.ConvertTime(UtcNow, Zone).DateTime;

    public DateOnly Today => DateOnly.FromDateTime(LocalNow);

    /// <summary>Site wall clock of a value Mindbody sent without an offset (the SDK attached an arbitrary offset to it).</summary>
    public static DateTime WallOf(DateTimeOffset sdkParsed) => DateTime.SpecifyKind(sdkParsed.DateTime, DateTimeKind.Unspecified);

    /// <summary>Site wall clock of a true instant.</summary>
    public DateTime WallOfInstant(DateTimeOffset instant) => TimeZoneInfo.ConvertTime(instant, Zone).DateTime;

    public DateTimeOffset InstantOfWall(DateTime wall)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (Zone.IsInvalidTime(wall)) wall = wall.AddHours(1);
        return new DateTimeOffset(wall, Zone.GetUtcOffset(wall));
    }

    public string Iso(DateTime wall) => InstantOfWall(wall).ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);

    public string IsoOfOffsetless(DateTimeOffset sdkParsed) => Iso(WallOf(sdkParsed));

    public string IsoOfInstant(DateTimeOffset instant) => Iso(WallOfInstant(instant));

    /// <summary>
    /// Mindbody reads the date-times we send as site-local wall clocks, whatever offset they carry, and the SDK writes
    /// every DateTimeOffset as a UTC instant, so the site wall clock must be sent as if it were UTC.
    /// </summary>
    public static DateTimeOffset ForWire(DateTime wall) => new(DateTime.SpecifyKind(wall, DateTimeKind.Unspecified), TimeSpan.Zero);

    /// <summary>
    /// Date-ranged reads take UTC instants that the studio converts to its own calendar days, so a day is passed as the
    /// instant of that day's local noon, which falls on the intended site day in every time zone.
    /// </summary>
    public DateTimeOffset DayArg(DateOnly day) => InstantOfWall(day.ToDateTime(new TimeOnly(12, 0)));

    public static TimeZoneInfo ResolveZone(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new TimeZoneNotFoundException("The studio did not report a time zone.");
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            if (TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out var win) && win is not null)
                return TimeZoneInfo.FindSystemTimeZoneById(win);
            if (TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out var iana) && iana is not null)
                return TimeZoneInfo.FindSystemTimeZoneById(iana);
            throw;
        }
    }
}

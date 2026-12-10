using System;
using System.Globalization;
using System.Linq;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Studio time handling. Mindbody reports class, availability and appointment times as the studio's
/// wall-clock time; the UTC offset the SDK attaches to them is not the studio's, so only the wall-clock
/// part is used and the offset is rebuilt from the studio's time zone for that date.
/// </summary>
public static class StudioTime
{
    private const string FORMAT = "yyyy-MM-dd'T'HH:mm:ssK";

    /// <summary>Wall-clock time in the studio's zone to an instant (handles DST gaps and overlaps).</summary>
    public static DateTimeOffset FromWallClock(DateTime wallClock, TimeZoneInfo zone)
    {
        var unspecified = DateTime.SpecifyKind(wallClock, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(unspecified))
            unspecified = unspecified.AddHours(1); // spring-forward gap: the next valid time
        var offset = zone.IsAmbiguousTime(unspecified) ? zone.GetAmbiguousTimeOffsets(unspecified).Max() : zone.GetUtcOffset(unspecified);
        return new DateTimeOffset(unspecified, offset);
    }

    public static DateTimeOffset FromMindbody(DateTimeOffset reported, TimeZoneInfo zone) => FromWallClock(reported.DateTime, zone);

    /// <summary>ISO-8601 date-time with UTC offset, in the studio's zone.</summary>
    public static string Format(DateTimeOffset instant, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(instant, zone);
        return local.ToString(FORMAT, CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// A request date for Mindbody: the SDK writes query dates in UTC and Mindbody compares only the
    /// date, so noon UTC of the intended studio calendar date always carries that date.
    /// </summary>
    public static DateTimeOffset RequestDate(DateOnly day) =>
        new(day.Year, day.Month, day.Day, 12, 0, 0, TimeSpan.Zero);

    public static DateOnly Today(TimeZoneInfo zone, TimeProvider clock) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), zone).DateTime);
}

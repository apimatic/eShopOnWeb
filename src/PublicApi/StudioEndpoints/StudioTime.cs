using System;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Every conversion between what Mindbody says / wants and real instants lives here, so that the
/// answer to "is that a UTC instant or a site-local clock value stamped as UTC?" is made in one place.
/// The SDK reads a timestamp that has no offset as UTC, and writes every request time as UTC.
/// </summary>
public static class StudioTime
{
    /// <summary>Mindbody returns site-local clock values without an offset (the SDK stamps them UTC).</summary>
    public const bool ResponseTimesAreSiteLocal = true;

    /// <summary>Mindbody reads the clock fields of a request time as site-local.</summary>
    public const bool RequestTimesAreSiteLocal = true;

    /// <summary>The real instant of a time Mindbody returned.</summary>
    public static DateTimeOffset Instant(DateTimeOffset fromMindbody, TimeZoneInfo zone)
        => ResponseTimesAreSiteLocal ? FromLocalClock(fromMindbody.DateTime, zone) : fromMindbody;

    /// <summary>The value to put in a request so Mindbody understands the given instant.</summary>
    public static DateTimeOffset ToWire(DateTimeOffset instant, TimeZoneInfo zone)
    {
        if (!RequestTimesAreSiteLocal) return instant;
        var local = TimeZoneInfo.ConvertTime(instant, zone).DateTime;
        return new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), TimeSpan.Zero);
    }

    /// <summary>The instant of a site-local wall clock; a clock inside a DST gap moves forward.</summary>
    public static DateTimeOffset FromLocalClock(DateTime clock, TimeZoneInfo zone)
    {
        clock = DateTime.SpecifyKind(clock, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(clock)) clock = clock.AddHours(1);
        return new DateTimeOffset(clock, zone.GetUtcOffset(clock));
    }

    /// <summary>ISO-8601 date-time with the site's UTC offset for that instant.</summary>
    public static DateTimeOffset ToSite(DateTimeOffset instant, TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(instant, zone);

    public static DateOnly Today(TimeZoneInfo zone) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime);

    /// <summary>
    /// A date for a request whose time is ignored (Mindbody compares the date part only): noon is
    /// the same calendar date in every zone however it is read.
    /// </summary>
    public static DateTimeOffset DateOnWire(DateOnly date) => new(date.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);

    public static DateTimeOffset StartOfDay(DateOnly date, TimeZoneInfo zone) => FromLocalClock(date.ToDateTime(TimeOnly.MinValue), zone);
}

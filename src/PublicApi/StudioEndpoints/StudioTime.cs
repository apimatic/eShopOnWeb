using System;
using System.Globalization;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Mindbody reports class and availability times as the studio's local wall clock WITHOUT an offset; the SDK
/// reads such text with the host's offset (or 0), so the wall clock is the <c>DateTime</c> part, never the UTC instant.
/// Every time the app returns carries the studio zone's real UTC offset.
/// </summary>
public static class StudioTime
{
    /// <summary>
    /// The studio-local wall clock of a time read from Mindbody. The SDK's model reader gives text without an
    /// offset the HOST's local offset (observed: a UTC+5 host turned 14:00 into 14:00+05:00), so a value whose
    /// offset is the host's own carries the wall clock in its digits; any other offset is a real instant.
    /// </summary>
    public static DateTime Wall(DateTimeOffset value, TimeZoneInfo zone) =>
        value.Offset == TimeZoneInfo.Local.GetUtcOffset(value.DateTime) || value.Offset == TimeSpan.Zero
            ? value.DateTime
            : TimeZoneInfo.ConvertTime(value, zone).DateTime;

    public static DateTimeOffset Instant(DateTime wall, TimeZoneInfo zone)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wall)) wall = wall.AddHours(1);
        var offset = zone.IsAmbiguousTime(wall) ? zone.GetAmbiguousTimeOffsets(wall)[0] : zone.GetUtcOffset(wall);
        return new DateTimeOffset(wall, offset);
    }

    public static string Iso(DateTime wall, TimeZoneInfo zone) =>
        Instant(wall, zone).ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);

    public static DateTime NowWall(TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime;

    /// <summary>
    /// A time in a request BODY. The SDK writes it with an offset, and Mindbody ignores a numeric offset and
    /// reads the digits as the studio's wall clock (verified in the sandbox), so the wall clock goes out with +00:00.
    /// Query-string times are different: the SDK writes those as UTC 'Z', which Mindbody converts, so they use <see cref="Instant"/>.
    /// </summary>
    public static DateTimeOffset BodyTime(DateTime wall) => new(DateTime.SpecifyKind(wall, DateTimeKind.Unspecified), TimeSpan.Zero);
}

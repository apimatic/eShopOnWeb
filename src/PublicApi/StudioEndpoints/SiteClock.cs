using System;
using System.Globalization;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Studio times. Mindbody sends many times as the studio's wall clock without an offset, and the SDK stamps those
/// with the offset of whatever machine runs the app; so a wall clock is always read from <c>.DateTime</c> and the
/// studio's own offset for that moment is applied here.
/// </summary>
public static class SiteClock
{
    public const string IsoFormat = "yyyy-MM-dd'T'HH:mm:sszzz";

    public static DateTimeOffset FromWall(DateTime wall, TimeZoneInfo tz)
    {
        var unspecified = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        TimeSpan offset;
        if (tz.IsInvalidTime(unspecified))
            offset = tz.BaseUtcOffset;
        else if (tz.IsAmbiguousTime(unspecified))
            offset = Max(tz.GetAmbiguousTimeOffsets(unspecified));
        else
            offset = tz.GetUtcOffset(unspecified);
        return new DateTimeOffset(unspecified, offset);
    }

    private static TimeSpan Max(TimeSpan[] offsets)
    {
        var best = offsets[0];
        foreach (var o in offsets) if (o > best) best = o;
        return best;
    }

    /// <summary>Wall clock of an instant in the studio zone.</summary>
    public static DateTime ToWall(DateTimeOffset instant, TimeZoneInfo tz) => TimeZoneInfo.ConvertTime(instant, tz).DateTime;

    public static string Iso(DateTimeOffset v) => v.ToString(IsoFormat, CultureInfo.InvariantCulture);

    public static string Iso(DateTime wall, TimeZoneInfo tz) => Iso(FromWall(wall, tz));

    public static DateOnly Today(TimeZoneInfo tz) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, tz).DateTime);

    /// <summary>
    /// A calendar day as the value Mindbody filters on. The SDK writes request dates as UTC instants and the API reads
    /// them in the studio's zone, so a day is sent as noon of that day in the studio's zone (never near a day boundary).
    /// </summary>
    public static DateTimeOffset DateFilter(DateOnly d, TimeZoneInfo tz) => FromWall(d.ToDateTime(new TimeOnly(12, 0)), tz);
}

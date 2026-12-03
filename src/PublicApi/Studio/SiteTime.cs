using System;
using System.Globalization;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Time helpers: every time the app returns is an ISO-8601 date-time with its UTC offset.</summary>
public static class SiteTime
{
    public const string IsoFormat = "yyyy-MM-dd'T'HH:mm:sszzz";

    public static string Iso(DateTimeOffset value) => value.ToString(IsoFormat, CultureInfo.InvariantCulture);

    /// <summary>The instant expressed with the site's offset for that instant (daylight saving included).</summary>
    public static DateTimeOffset InSite(DateTimeOffset instant, TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(instant, zone);

    /// <summary>
    /// Mindbody sends class, availability and visit times as the site's local wall-clock time with no offset. The
    /// SDK attaches an arbitrary offset (the host machine's) to such a value, so the offset is meaningless: keep the
    /// wall clock and interpret it in the site's zone.
    /// </summary>
    public static DateTimeOffset FromProvider(DateTimeOffset value, TimeZoneInfo zone) => FromLocal(value.DateTime, zone);

    /// <summary>A local wall-clock time in the zone as an instant (a gap moves forward, an ambiguity takes the first).</summary>
    public static DateTimeOffset FromLocal(DateTime wall, TimeZoneInfo zone)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wall))
            wall = wall.AddHours(1);
        var offset = zone.GetUtcOffset(wall);
        if (zone.IsAmbiguousTime(wall))
            offset = zone.GetAmbiguousTimeOffsets(wall)[0] > zone.GetAmbiguousTimeOffsets(wall)[1]
                ? zone.GetAmbiguousTimeOffsets(wall)[0]
                : zone.GetAmbiguousTimeOffsets(wall)[1];
        return new DateTimeOffset(wall, offset);
    }

    /// <summary>Today's date in the site's zone.</summary>
    public static DateOnly Today(TimeZoneInfo zone, TimeProvider? time = null) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime((time ?? TimeProvider.System).GetUtcNow(), zone).DateTime);

    /// <summary>Parses a date (yyyy-MM-dd) or an ISO-8601 date-time; the result is the calendar date in the site zone.</summary>
    public static bool TryParseDate(string? text, TimeZoneInfo zone, out DateOnly date)
    {
        date = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        text = text.Trim();
        if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
            return true;
        if (text.Contains('T') &&
            DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto))
        {
            // With an offset it is an instant: take its date in the site zone. Without one, the date as written.
            var hasOffset = text.EndsWith("Z", StringComparison.OrdinalIgnoreCase) ||
                            System.Text.RegularExpressions.Regex.IsMatch(text, @"[+-]\d{2}:?\d{2}$");
            date = hasOffset ? DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(dto, zone).DateTime) : DateOnly.FromDateTime(dto.DateTime);
            return true;
        }
        return false;
    }
}

using System;
using System.Globalization;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Mindbody sends class and availability times as the studio wall-clock time with no UTC offset, and the SDK
/// parses them into a <see cref="DateTimeOffset"/> carrying whatever offset this server happens to have.
/// Only the wall-clock part is trustworthy: the studio zone supplies the real offset.
/// </summary>
public static class SiteTime
{
    /// <summary>Re-reads a Mindbody time as the studio wall-clock time, with the studio real offset for that moment.</summary>
    public static DateTimeOffset FromMindbody(DateTimeOffset value, TimeZoneInfo zone) => ToOffset(value.DateTime, zone);

    public static DateTimeOffset ToOffset(DateTime wall, TimeZoneInfo zone)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wall)) wall = wall.AddHours(1); // spring-forward gap
        var offset = zone.IsAmbiguousTime(wall) ? zone.GetAmbiguousTimeOffsets(wall)[^1] : zone.GetUtcOffset(wall);
        return new DateTimeOffset(wall, offset);
    }

    public static DateTime Today(TimeZoneInfo zone, TimeProvider? time = null) =>
        TimeZoneInfo.ConvertTime((time ?? TimeProvider.System).GetUtcNow(), zone).Date;

    private static readonly System.Text.RegularExpressions.Regex HasOffset =
        new(@"(Z|[+-]\d{2}(:?\d{2})?)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>A date-time with an offset is an instant; one without is the studio's wall-clock time.</summary>
    public static bool TryParseInstant(string? text, TimeZoneInfo zone, out DateTimeOffset value)
    {
        value = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        text = text.Trim();
        if (text.Length < 16 || !text.Contains('T')) return false;
        if (HasOffset.IsMatch(text))
        {
            if (!DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto)) return false;
            value = ToOffset(TimeZoneInfo.ConvertTime(dto, zone).DateTime, zone);
            return true;
        }
        if (!DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var wall)) return false;
        value = ToOffset(wall, zone);
        return true;
    }

    /// <summary>Accepts yyyy-MM-dd or an ISO date-time; the calendar date as written is used.</summary>
    public static bool TryParseDate(string? text, out DateTime date)
    {
        date = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
        {
            date = dto.DateTime.Date;
            return true;
        }
        return false;
    }
}

using System;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Time handling for the studio. Mindbody returns wall-clock times of the studio's site; the SDK labels a
/// value with no offset as UTC, so the <c>DateTime</c> part of a parsed value is read as site wall clock and
/// given the site's real UTC offset for that instant. Date-only request values are sent at 12:00 UTC so the
/// SDK's UTC rewrite cannot move them to another calendar day.
/// </summary>
public static class StudioTime
{
    /// <summary>Site wall-clock time to an instant with the site's offset. Null for a time that does not exist (spring forward).</summary>
    public static DateTimeOffset? FromWall(DateTime wall, TimeZoneInfo zone)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wall)) return null;

        TimeSpan offset;
        if (zone.IsAmbiguousTime(wall))
        {
            // fall-back hour: take the first occurrence (the larger, daylight offset)
            var offsets = zone.GetAmbiguousTimeOffsets(wall);
            offset = offsets[0];
            foreach (var o in offsets)
                if (o > offset) offset = o;
        }
        else
        {
            offset = zone.GetUtcOffset(wall);
        }
        return new DateTimeOffset(wall, offset);
    }

    /// <summary>A parsed SDK value whose wall-clock digits are the site's local time.</summary>
    public static DateTimeOffset? FromSdkWall(DateTimeOffset sdkValue, TimeZoneInfo zone) => FromWall(sdkValue.DateTime, zone);

    /// <summary>A true UTC instant to the site's offset.</summary>
    public static DateTimeOffset FromUtc(DateTimeOffset instant, TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(instant, zone);

    /// <summary>The calendar date to send for a date-only query member.</summary>
    public static DateTimeOffset QueryDate(DateOnly date) =>
        new(date.Year, date.Month, date.Day, 12, 0, 0, TimeSpan.Zero);

    public static DateOnly Today(TimeZoneInfo zone, DateTimeOffset now) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
}

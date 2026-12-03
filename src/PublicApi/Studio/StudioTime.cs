using System;
using System.Globalization;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Time handling for Mindbody. The API sends studio-local wall-clock times with no offset ("2026-12-05T07:00:00").
/// The SDK labels such a value with an offset of its own (the machine's zone, or UTC), so only the wall clock
/// (<see cref="DateTimeOffset.DateTime"/>) is trusted here, and the studio zone supplies the real offset.
/// That keeps every answer identical whatever zone the host runs in, and across daylight-saving changes.
/// </summary>
public static class StudioTime
{
    public const string IsoFormat = "yyyy-MM-dd'T'HH:mm:sszzz";

    /// <summary>The studio-local wall clock carried by a value read from the SDK.</summary>
    public static DateTime Wall(DateTimeOffset fromSdk) => DateTime.SpecifyKind(fromSdk.DateTime, DateTimeKind.Unspecified);

    /// <summary>ISO-8601 date-time with the studio's UTC offset for that wall-clock time.</summary>
    public static string Format(DateTime wall, TimeZoneInfo zone)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wall)) wall = wall.AddHours(1); // inside a spring-forward gap
        var offset = zone.GetUtcOffset(wall);
        return new DateTimeOffset(wall, offset).ToString(IsoFormat, CultureInfo.InvariantCulture);
    }

    public static string Format(DateTimeOffset fromSdk, TimeZoneInfo zone) => Format(Wall(fromSdk), zone);

    /// <summary>
    /// A value to put on the wire: Mindbody reads the date/time as studio-local, so the wall clock is kept and
    /// labelled UTC (the SDK writes UTC) so nothing is shifted.
    /// </summary>
    public static DateTimeOffset ToWire(DateTime wall) =>
        new(DateTime.SpecifyKind(wall, DateTimeKind.Unspecified), TimeSpan.Zero);

    /// <summary>
    /// The true instant of a studio wall-clock time. Some Mindbody calls (availability, appointments) read a
    /// UTC-labelled value as an instant and convert it to studio time, so those get the real instant.
    /// </summary>
    public static DateTimeOffset ToInstant(DateTime wall, TimeZoneInfo zone)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wall)) wall = wall.AddHours(1);
        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(wall, zone), TimeSpan.Zero);
    }

    /// <summary>A calendar date safe from zone shifts of up to half a day either way (date of birth).</summary>
    public static DateTimeOffset ToNoonUtc(DateTime date) =>
        new(DateTime.SpecifyKind(date.Date.AddHours(12), DateTimeKind.Unspecified), TimeSpan.Zero);

    public static DateTime Today(TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).Date;

    public static DateTime Now(TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime;

    public static bool TryParseDate(string? text, out DateTime date)
    {
        date = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (DateTime.TryParseExact(text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date)) return true;
        // also accept a full ISO date-time: its date part is the day asked for
        if (text.Length >= 10 && DateTime.TryParseExact(text[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date)) return true;
        return false;
    }

    /// <summary>
    /// Reads a caller-supplied date-time into the studio's wall clock. A value with an offset or 'Z' is converted
    /// to the studio zone; a value with none is taken to be studio-local already.
    /// </summary>
    public static bool TryParseToStudioWall(string? text, TimeZoneInfo zone, out DateTime wall)
    {
        wall = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (!DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)) return false;
        wall = parsed.Kind == DateTimeKind.Unspecified
            ? parsed
            : DateTime.SpecifyKind(TimeZoneInfo.ConvertTime(new DateTimeOffset(parsed), zone).DateTime, DateTimeKind.Unspecified);
        return true;
    }
}
